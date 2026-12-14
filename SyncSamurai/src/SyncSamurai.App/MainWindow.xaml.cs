using System.Collections.Specialized;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows.Interop;
using System.Windows;
using SyncSamurai.App.Infrastructure;
using SyncSamurai.App.ViewModels;

namespace SyncSamurai.App;

public partial class MainWindow : Window
{
    private readonly TrayIcon _tray = new();
    private bool _exiting;
    private bool _sessionEnding;
    private bool _askingToClose;

    public MainWindow()
    {
        InitializeComponent();
        // A short window gets a shorter log, so it is never cut off under the status bar.
        SizeChanged += (_, _) => LogCard.Height = Math.Clamp(ActualHeight - 620, 70, 170);
        _monitor.Status += ShowDeviceStatus;
        _monitor.Moved += MoveMonitor;
        if (DataContext is MainViewModel main) _monitor.Start(main.Paths, main.Settings);
        Closed += (_, _) => _monitorWindow?.Close();
        Title = $"SyncSamurai Pro v{SyncSamurai.Protocol.AppVersion.Text}";
        var vm = (MainViewModel)DataContext;

        // The remembered job is scrolled into view; the folder column is only needed in the flat list.
        void FolderColumn() => Grid.Columns[^1].Visibility = vm.TreeView ? Visibility.Collapsed : Visibility.Visible;
        FolderColumn();
        ContentRendered += (_, _) => { if (vm.Selected is { } job) JobList.ScrollIntoView(job); };
        vm.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(MainViewModel.TreeView)) FolderColumn();
            if (e.PropertyName == nameof(MainViewModel.ShownLog))
                Dispatcher.BeginInvoke(() => { if (LogList.Items.Count > 0) LogList.ScrollIntoView(LogList.Items[^1]); },
                    System.Windows.Threading.DispatcherPriority.Background);
        };

        // Keyboard shortcuts: tooltips and the hint line show the current keys; a problem with a key is noted in the log.
        _showShortcuts = new RelayCommand(() => Views.HotkeysWindow.Show(this, vm));
        Loaded += (_, _) => { ApplyHotkeyTips(); vm.CheckShortcutsAtStart(); };
        vm.HotkeysChanged += ApplyHotkeyTips;

        // Keep the log scrolled to the newest line.
        ((INotifyCollectionChanged)LogList.Items).CollectionChanged += (_, e) =>
        {
            if (e.Action == NotifyCollectionChangedAction.Add && LogList.Items.Count > 0)
                LogList.ScrollIntoView(LogList.Items[^1]);
        };

        Views.AutoUpdate.Start(this, vm);
        _tray.OpenRequested += ShowFromTray;
        _tray.ExitRequested += ExitApp;
        _tray.RunAllRequested += () => vm.RunAutomaticJobsNow();
        _tray.PauseToggled += paused => vm.AutomationPaused = paused;
        _tray.SetPaused(vm.AutomationPaused);
        vm.Notify += (title, text, problem) => _tray.ShowBalloon(title, text, problem);
        // A new, cloned or renamed job is selected, scrolled into view and given the keyboard focus.
        vm.JumpToJob += job => Dispatcher.BeginInvoke(() =>
        {
            JobList.UpdateLayout();
            JobList.ScrollIntoView(job);
            JobList.UpdateLayout();
            if (JobList.ItemContainerGenerator.ContainerFromItem(job) is System.Windows.Controls.ListBoxItem item)
            {
                item.BringIntoView();
                item.Focus();
            }
        }, System.Windows.Threading.DispatcherPriority.Background);
        vm.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(MainViewModel.TrayText)) _tray.SetTooltip(vm.TrayText);
            if (e.PropertyName == nameof(MainViewModel.AutomationPaused)) _tray.SetPaused(vm.AutomationPaused);
        };
        _tray.SetTooltip(vm.TrayText);

        // Jobs set to run "when I sign out or shut down": Windows waits, showing our reason, until they finish.
        Application.Current.SessionEnding += (_, _) =>
        {
            _sessionEnding = true; // signing out or shutting down: no questions
            IntPtr hwnd = new WindowInteropHelper(this).EnsureHandle();
            try { vm.RunSignOutJobs(reason => ShutdownBlockReasonCreate(hwnd, reason)); }
            finally { ShutdownBlockReasonDestroy(hwnd); }
        };
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool ShutdownBlockReasonCreate(IntPtr hwnd, string reason);

    [DllImport("user32.dll")]
    private static extern bool ShutdownBlockReasonDestroy(IntPtr hwnd);

    private void Sort_Click(object sender, RoutedEventArgs e)
    {
        var vm = (MainViewModel)DataContext;
        var menu = new System.Windows.Controls.ContextMenu
        {
            PlacementTarget = SortButton,
            Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom,
        };
        foreach (var (key, text, _) in MainViewModel.SortChoices)
        {
            var mi = new System.Windows.Controls.MenuItem { Header = text, IsChecked = key == vm.SortKey };
            string k = key;
            mi.Click += (_, _) => vm.SetSort(k);
            menu.Items.Add(mi);
            if (key is "NameDesc" or "UsedOld" or "AddedOld") menu.Items.Add(new System.Windows.Controls.Separator());
        }
        menu.IsOpen = true;
    }

    // ---------------- keyboard shortcuts ----------------

    private System.Windows.Input.ICommand? _showShortcuts;
    private readonly Dictionary<System.Windows.Controls.Button, string> _tipBase = new();

    private System.Windows.Input.ICommand? CommandFor(string id) =>
        id == "shortcuts" ? _showShortcuts : ((MainViewModel)DataContext).CommandFor(id);

    /// <summary>
    /// Runs the command that has the key just pressed. Plain Esc, Delete and Insert only count while the job list has the focus,
    /// and keys that also edit text (Ctrl+C, Ctrl+Left, ...) are left alone while typing in a text box.
    /// </summary>
    protected override void OnPreviewKeyDown(System.Windows.Input.KeyEventArgs e)
    {
        base.OnPreviewKeyDown(e);
        if (e.Handled || DataContext is not MainViewModel vm) return;
        if (Infrastructure.HotkeyKeys.FromEvent(e) is not { } chord || vm.Hotkeys.Find(chord) is not { } id) return;
        if (chord.IsListKey && !JobList.IsKeyboardFocusWithin) return;
        bool typing = System.Windows.Input.Keyboard.FocusedElement is System.Windows.Controls.Primitives.TextBoxBase
            or System.Windows.Controls.PasswordBox or System.Windows.Controls.ComboBox { IsEditable: true };
        if (typing && chord.IsTextEditing) return;
        e.Handled = true;
        var command = CommandFor(id);
        if (command is not null && command.CanExecute(null)) command.Execute(null);
    }

    private static IEnumerable<T> Descendants<T>(DependencyObject root) where T : DependencyObject
    {
        for (int i = 0; i < System.Windows.Media.VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = System.Windows.Media.VisualTreeHelper.GetChild(root, i);
            if (child is T t) yield return t;
            foreach (var d in Descendants<T>(child)) yield return d;
        }
    }

    /// <summary>The toolbar tooltips end with the keys of their command, for example "(F5, Alt+A)".</summary>
    private void ApplyHotkeyTips()
    {
        var vm = (MainViewModel)DataContext;
        foreach (var info in Core.Hotkeys.HotkeyCatalog.All)
        {
            if (CommandFor(info.Id) is not { } command) continue;
            string keys = vm.KeyText(info.Id, all: true);
            foreach (var b in Descendants<System.Windows.Controls.Button>(this).Where(b => ReferenceEquals(b.Command, command)))
            {
                if (!_tipBase.TryGetValue(b, out var text))
                {
                    text = System.Text.RegularExpressions.Regex.Replace(b.ToolTip as string ?? info.Explain, @"\s*\((?:Ctrl|Alt|Shift|F\d)[^)]*\)$", "");
                    _tipBase[b] = text;
                }
                b.ToolTip = keys.Length == 0 ? text : $"{text} ({keys})";
            }
        }
        string Hint(string id, string name) => vm.KeyText(id) is { Length: > 0 } k ? $"{k} {name} · " : "";
        KeyHint.Text = Hint("analyze", "Analyze") + Hint("sync", "Sync") + "right-click a row to choose a side";
    }

    private void Group_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is string key) ((MainViewModel)DataContext).ShowOverview(key);
    }

    private void Overview_DoubleClick(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        // Only on a row: a double-click on a column header sorts.
        if (e.OriginalSource is DependencyObject source
            && System.Windows.Controls.ItemsControl.ContainerFromElement(OverviewGrid, source) is System.Windows.Controls.DataGridRow { Item: JobItemViewModel job })
            OpenFromOverview(job);
    }

    private void Overview_KeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key != System.Windows.Input.Key.Enter || OverviewGrid.SelectedItem is not JobItemViewModel job) return;
        e.Handled = true;
        OpenFromOverview(job);
    }

    private void OpenFromOverview(JobItemViewModel job)
    {
        ((MainViewModel)DataContext).Selected = job;
        JobList.ScrollIntoView(job);
    }

    private readonly Views.DeviceMonitorView _monitor = new();
    private Views.DeviceMonitorWindow? _monitorWindow;
    private bool _movingMonitor;

    /// <summary>The header button: the Device Monitor in a window of its own (this window is minimized); pressed again it goes away.</summary>
    private void DeviceMonitor_Click(object sender, RoutedEventArgs e)
    {
        if (_monitor.Mode == Views.MonitorMode.None) MoveMonitor(Views.MonitorMode.Window);
        else if (_monitor.Mode == Views.MonitorMode.Window) { _monitorWindow?.Activate(); }
        else MoveMonitor(Views.MonitorMode.None);
    }

    /// <summary>Shows the Device Monitor in its own window, on the left or right half of this window, across all of it, or not at all.
    /// Nothing is remembered: the next start is always the normal view.</summary>
    private void MoveMonitor(Views.MonitorMode mode)
    {
        _movingMonitor = true;
        try
        {
            // let go of wherever it is now
            if (_monitorWindow is not null)
            {
                _monitorWindow.Release();
                var old = _monitorWindow;
                _monitorWindow = null;
                old.Close();
            }
            MonitorSlot.Child = null;
            MonitorSlot.Visibility = MonLeftSplitter.Visibility = MonRightSplitter.Visibility = Visibility.Collapsed;
            MonLeftCol.Width = MonLeftSplitCol.Width = MonRightSplitCol.Width = MonRightCol.Width = new GridLength(0);
            MainCol.Width = new GridLength(1, GridUnitType.Star);
            MainBody.Visibility = Visibility.Visible;

            switch (mode)
            {
                case Views.MonitorMode.Window:
                    _monitorWindow = new Views.DeviceMonitorWindow(_monitor);
                    _monitorWindow.Closed += MonitorWindowClosed;
                    _monitor.Mode = mode;
                    _monitorWindow.Show();
                    WindowState = WindowState.Minimized;
                    break;
                case Views.MonitorMode.Left:
                    MonLeftCol.Width = new GridLength(1, GridUnitType.Star);
                    MonLeftSplitCol.Width = new GridLength(5);
                    MonLeftSplitter.Visibility = Visibility.Visible;
                    Dock(mode, 0);
                    break;
                case Views.MonitorMode.Right:
                    MonRightCol.Width = new GridLength(1, GridUnitType.Star);
                    MonRightSplitCol.Width = new GridLength(5);
                    MonRightSplitter.Visibility = Visibility.Visible;
                    Dock(mode, 4);
                    break;
                case Views.MonitorMode.Full:
                    MonLeftCol.Width = new GridLength(1, GridUnitType.Star);
                    MainCol.Width = new GridLength(0);
                    MainBody.Visibility = Visibility.Collapsed;
                    Dock(mode, 0);
                    break;
                default:
                    _monitor.Mode = Views.MonitorMode.None;
                    break;
            }
        }
        finally { _movingMonitor = false; }
    }

    private void Dock(Views.MonitorMode mode, int column)
    {
        System.Windows.Controls.Grid.SetColumn(MonitorSlot, column);
        MonitorSlot.Child = _monitor;
        MonitorSlot.Visibility = Visibility.Visible;
        _monitor.Mode = mode;
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
    }

    /// <summary>The monitor's own window was closed with its X: back to the normal main window.</summary>
    private void MonitorWindowClosed(object? sender, EventArgs e)
    {
        if (_movingMonitor) return;
        _monitorWindow?.Release();
        _monitorWindow = null;
        _monitor.Mode = Views.MonitorMode.None;
        if (IsVisible || ShowInTaskbar) { if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal; Activate(); }
    }

    private bool? _devicesOn;
    private int _backingUp;

    /// <summary>Green "Mobile &amp; Remote Devices" while it is switched on; a pulsing glow on "Device Monitor" while devices back up.</summary>
    private void ShowDeviceStatus(bool on, int backingUp)
    {
        if (_devicesOn != on)
        {
            _devicesOn = on;
            foreach (var part in new[] { DevicesIcon, DevicesLabel })
                if (on) part.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, "OkBrush");
                else part.ClearValue(System.Windows.Controls.TextBlock.ForegroundProperty);
            DevicesButton.ToolTip = (on ? "On: p" : "Off. P") + "hones, other PCs, Macs and Linux machines " + (on ? "can back up to this PC" : "back up to this PC once you switch it on");
        }
        if ((_backingUp > 0) != (backingUp > 0)) Glow(backingUp > 0);
        if (_backingUp != backingUp)
            MonitorButton.ToolTip = backingUp > 0 ? $"{backingUp} device(s) backing up now. Click to watch."
                : "Watch your devices' backups as they run: size, progress, speed and duration";
        _backingUp = backingUp;
    }

    private void Glow(bool on)
    {
        if (!on)
        {
            MonitorButton.Effect = null;
            MonitorButton.ClearValue(BackgroundProperty);
            MonitorIcon.ClearValue(System.Windows.Controls.TextBlock.ForegroundProperty);
            return;
        }
        var green = (System.Windows.Media.Color)FindResource("GoodGreenColor");
        var fill = new System.Windows.Media.SolidColorBrush(green) { Opacity = 0.2 };
        var halo = new System.Windows.Media.Effects.DropShadowEffect { Color = green, ShadowDepth = 0, BlurRadius = 6, Opacity = 1 };
        System.Windows.Media.Animation.DoubleAnimation Pulse(double from, double to) => new(from, to, TimeSpan.FromSeconds(0.8))
        {
            AutoReverse = true, RepeatBehavior = System.Windows.Media.Animation.RepeatBehavior.Forever,
        };
        fill.BeginAnimation(System.Windows.Media.Brush.OpacityProperty, Pulse(0.15, 0.55));
        halo.BeginAnimation(System.Windows.Media.Effects.DropShadowEffect.BlurRadiusProperty, Pulse(4, 22));
        MonitorButton.Background = fill;
        MonitorButton.Effect = halo;
        MonitorIcon.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, "OkBrush");
    }

    /// <summary>Each logo with a small picture of itself; the one in use is ticked.</summary>
    private static System.Windows.Controls.MenuItem LogoMenu(MainViewModel vm)
    {
        var logos = new System.Windows.Controls.MenuItem { Header = "Logo Selection" };
        var groups = new Dictionary<string, System.Windows.Controls.MenuItem>();
        foreach (var logo in Core.Logos.All)
        {
            var line = new System.Windows.Controls.StackPanel { Orientation = System.Windows.Controls.Orientation.Horizontal };
            line.Children.Add(new System.Windows.Controls.Image
            {
                Source = new System.Windows.Media.Imaging.BitmapImage(LogoManager.Picture(logo.Id)),
                Width = 40, Height = 40, Margin = new Thickness(0, 2, 10, 2),
            });
            line.Children.Add(new System.Windows.Controls.TextBlock { Text = logo.Name, VerticalAlignment = VerticalAlignment.Center });
            var item = new System.Windows.Controls.MenuItem { Header = line, IsChecked = LogoManager.Current == logo.Id };
            item.Click += (_, _) => vm.SetLogo(logo.Id);
            var into = logos;
            if (logo.Group.Length > 0 && !groups.TryGetValue(logo.Group, out into))
            {
                logos.Items.Add(into = groups[logo.Group] = new System.Windows.Controls.MenuItem { Header = logo.Group });
            }
            into.Items.Add(item);
        }
        return logos;
    }

    /// <summary>The Preferences drop-down, Settings last. Uninstall and About the Developer live only in Settings.</summary>
    private void Preferences_Click(object sender, RoutedEventArgs e)
    {
        var vm = (MainViewModel)DataContext;
        var menu = new System.Windows.Controls.ContextMenu
        {
            PlacementTarget = PreferencesButton,
            Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom,
        };
        System.Windows.Controls.MenuItem Item(string header, Action act, bool? check = null)
        {
            var mi = new System.Windows.Controls.MenuItem { Header = header };
            if (check is bool c) mi.IsChecked = c;
            mi.Click += (_, _) => act();
            menu.Items.Add(mi);
            return mi;
        }
        Item("Import Jobs…", () => vm.ImportCommand.Execute(null)).IsEnabled = vm.ImportCommand.CanExecute(null);
        Item("Export Jobs…", () => vm.ExportCommand.Execute(null)).IsEnabled = vm.ExportCommand.CanExecute(null);
        Item("Logs…", () => vm.OpenLogsCommand.Execute(null));
        menu.Items.Add(new System.Windows.Controls.Separator());
        var fx = new System.Windows.Controls.MenuItem { Header = "Sound FX" };
        var fxOn = new System.Windows.Controls.MenuItem { Header = "Sound effects on", IsCheckable = true, IsChecked = vm.SoundsEnabled };
        fxOn.Click += (_, _) => vm.SoundsEnabled = fxOn.IsChecked;
        var fxChoose = new System.Windows.Controls.MenuItem { Header = "Choose the sounds…" };
        fxChoose.Click += (_, _) => Views.SoundFxWindow.Show(this, vm);
        fx.Items.Add(fxOn); fx.Items.Add(fxChoose);
        menu.Items.Add(fx);
        Item("Keyboard shortcuts…", () => _showShortcuts?.Execute(null)).InputGestureText = vm.KeyText("shortcuts");
        menu.Items.Add(new System.Windows.Controls.Separator());
        Item("Look: Match System Style", () => vm.SetTheme(ThemeChoice.System), vm.Settings.Theme == ThemeChoice.System);
        Item("Look: light", () => vm.SetTheme(ThemeChoice.Light), vm.Settings.Theme == ThemeChoice.Light);
        Item("Look: dark", () => vm.SetTheme(ThemeChoice.Dark), vm.Settings.Theme == ThemeChoice.Dark);
        var themes = new System.Windows.Controls.MenuItem { Header = "Color themes" };
        foreach (var t in Core.ColorThemes.All)
        {
            var choice = Enum.Parse<ThemeChoice>(t.Id);
            var mi = new System.Windows.Controls.MenuItem { Header = t.Name, IsChecked = vm.Settings.Theme == choice };
            mi.Click += (_, _) => vm.SetTheme(choice);
            themes.Items.Add(mi);
        }
        menu.Items.Add(themes);
        menu.Items.Add(new System.Windows.Controls.Separator());
        menu.Items.Add(LogoMenu(vm));
        menu.Items.Add(new System.Windows.Controls.Separator());
        Item("Mobile & Remote Devices…", () => vm.DevicesCommand.Execute(null));
        Item("Quick setup guide…", () => Views.QuickSetupWindow.Show(this, vm));
        Item("Check for updates…", () => Views.UpdateWindow.Show(this, vm));
        Item("Settings…", () => vm.SettingsCommand.Execute(null));
        menu.IsOpen = true;
    }

    /// <summary>Right-click on a progress bar: pick its colour.</summary>
    private void ProgressColor_RightClick(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        // In the file list only a row that is being copied has a bar; other rows keep their own menu.
        if (sender is FrameworkElement { DataContext: RowViewModel { IsCopying: false } } || DataContext is not MainViewModel vm) return;
        e.Handled = true;
        var menu = new System.Windows.Controls.ContextMenu { PlacementTarget = (UIElement)sender };
        foreach (var colour in Core.BarColors.For(ThemeManager.IsDark))
        {
            var label = new System.Windows.Controls.StackPanel { Orientation = System.Windows.Controls.Orientation.Horizontal };
            label.Children.Add(new System.Windows.Shapes.Rectangle
            {
                Width = 14, Height = 14, RadiusX = 3, RadiusY = 3, Margin = new Thickness(0, 0, 8, 0), Stroke = System.Windows.Media.Brushes.Gray,
                Fill = colour.Hex.Length == 0 ? (System.Windows.Media.Brush)FindResource("AccentFill")
                    : (System.Windows.Media.Brush)new System.Windows.Media.BrushConverter().ConvertFromString(colour.Hex)!,
            });
            label.Children.Add(new System.Windows.Controls.TextBlock { Text = colour.Name });
            var item = new System.Windows.Controls.MenuItem { Header = label, IsChecked = vm.Settings.ProgressColor == colour.Id };
            item.Click += (_, _) => vm.SetProgressColor(colour.Id);
            menu.Items.Add(item);
        }
        menu.IsOpen = true;
    }

    /// <summary>Right-click on a job: select it and show all its options. Right-clicking empty space shows nothing.</summary>
    private void JobList_ContextMenuOpening(object sender, System.Windows.Controls.ContextMenuEventArgs e)
    {
        var vm = (MainViewModel)DataContext;
        var item = System.Windows.Controls.ItemsControl.ContainerFromElement(JobList, e.OriginalSource as DependencyObject)
            as System.Windows.Controls.ListBoxItem;
        if (item?.DataContext is not JobItemViewModel job || JobList.ContextMenu is null)
        {
            e.Handled = true;
            return;
        }
        vm.Selected = job;
        Views.JobContextMenu.Fill(JobList.ContextMenu, vm, job);
    }

    /// <summary>"Shut down PC when done" on the main screen: a job change like any other, held until Apply Changes.</summary>
    private void ShutdownWhenDone_Click(object sender, RoutedEventArgs e)
    {
        var vm = (MainViewModel)DataContext;
        if (vm.Selected is { } job)
        {
            bool on = !job.Shown.ShutdownWhenDone;
            vm.ChangeJob(job, $"Shut down the PC when this job finishes: {(on ? "on" : "off")}", j => j.ShutdownWhenDone = on);
        }
        // Show the job's state (the click alone mustn't flip the box if the change wasn't taken).
        ShutdownWhenDoneBox.GetBindingExpression(System.Windows.Controls.Primitives.ToggleButton.IsCheckedProperty)?.UpdateTarget();
    }

    /// <summary>"Change folder" on the Left/Right card: pick the folder and tick what's in it.</summary>
    private void ChangeFolder_Click(object sender, RoutedEventArgs e)
    {
        var vm = (MainViewModel)DataContext;
        if (sender is not System.Windows.Controls.Button button || vm.Selected is not { } job) return;
        vm.ChangeFolder(job, (string)button.Tag == "Left");
    }

    private void Donate_Click(object sender, RoutedEventArgs e)
    {
        ClickSound.Play();
        Views.DonationWindow.Show(this);
    }

    public void ShowFromTray()
    {
        Show();
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
        Topmost = true;  // bring to front even if another app has focus
        Topmost = false;
        Focus();
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (!_exiting && !_sessionEnding)
        {
            e.Cancel = true;
            // After this method has returned: a window can't be closed or hidden from inside its own closing.
            Dispatcher.BeginInvoke(CloseByUser);
            return;
        }
        base.OnClosing(e);
    }

    /// <summary>The user closed the window (X, Alt+F4, taskbar): warn, and offer the tray or closing completely.</summary>
    private void CloseByUser()
    {
        if (_askingToClose || _exiting) return;
        var vm = (MainViewModel)DataContext;
        bool tray = vm.Settings.CloseToTray;
        bool firstTime = vm.Settings.CloseAskedInstall != AppSettings.InstallStamp();
        if (firstTime || !vm.Settings.SkipCloseWarning)
        {
            _askingToClose = true;
            var (choice, dontAsk) = Views.CloseChoiceWindow.Ask(this, firstTime, tray, vm.ServiceActive);
            _askingToClose = false;
            if (choice == Views.CloseChoiceWindow.Choice.Cancel) return;
            tray = choice == Views.CloseChoiceWindow.Choice.Tray;
            vm.RememberCloseChoice(tray, firstTime, dontAsk);
        }
        if (!tray) { ExitApp(); return; }
        Hide();
        vm.OnHiddenToTray();
    }

    /// <summary>Offers the quick setup guide once the window is on screen (first start after installing).</summary>
    public void OfferSetupGuide(Action afterwards)
    {
        void Rendered(object? s, EventArgs e)
        {
            ContentRendered -= Rendered;
            var vm = (MainViewModel)DataContext;
            vm.SetupGuideOffered();
            Views.QuickSetupWindow.Show(this, vm, afterwards);
        }
        ContentRendered += Rendered;
    }

    /// <summary>
    /// Once, on a first-time install, after the quick setup guide and the taskbar-pin help are done or skipped:
    /// asks whether to create the first job now. Waits until the window is showing.
    /// </summary>
    public void OfferFirstJob()
    {
        var vm = (MainViewModel)DataContext;
        if (!vm.Settings.FirstJobOfferPending) return;
        void Ask()
        {
            if (vm.Jobs.Count > 0) { vm.FirstJobOffered(); return; }
            var answer = ThemedBox.Show(this,
                "Would you like to create your first job now?\n\nA Backup job copies one folder to another (a drive, a NAS share…). " +
                "A Synchronize job keeps two folders the same. Nothing is copied until you run the job.\n\n" +
                "You can also do this any time with New Job.",
                "Create your first job", MessageBoxButton.YesNo, MessageBoxImage.Question);
            // Only ever asked once, whatever the answer. Noted afterwards, so the empty screen's own button isn't showing behind it.
            vm.FirstJobOffered();
            if (answer == MessageBoxResult.Yes && vm.NewJobCommand.CanExecute(null)) vm.NewJobCommand.Execute(null);
        }
        void Queue() => Dispatcher.BeginInvoke(Ask, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
        if (IsVisible) { Queue(); return; }
        void OnShown(object? s, DependencyPropertyChangedEventArgs e)
        {
            if (!IsVisible) return;
            IsVisibleChanged -= OnShown;
            Queue();
        }
        IsVisibleChanged += OnShown;
    }

    /// <summary>Setup is updating SyncSamurai: stop any running jobs and close, without asking.</summary>
    public void ExitForUpdate()
    {
        if (_exiting) return;
        _exiting = true;
        var vm = (MainViewModel)DataContext;
        vm.Shutdown();
        _tray.Dispose();
        Close();
        Application.Current.Shutdown();
    }

    private void ExitApp()
    {
        var vm = (MainViewModel)DataContext;
        if (vm.IsAnythingRunning &&
            ThemedBox.Show(this, "A sync is still running. Stop it and exit?\n\nFiles already copied are kept; the rest is picked up next time.",
                "SyncSamurai Pro", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
            return;

        if (vm.AnyPendingChanges)
        {
            var names = string.Join("\n", vm.Jobs.Where(j => j.HasPendingChanges).Select(j => "• " + j.Name));
            var answer = ThemedBox.Show(this,
                $"These jobs have changes that haven't been applied:\n\n{names}\n\nApply them before exiting?\n\n" +
                "Yes: apply and exit.\nNo: exit without them.\nCancel: stay in SyncSamurai Pro.",
                "Apply Changes", MessageBoxButton.YesNoCancel, MessageBoxImage.Question, MessageBoxResult.Yes);
            if (answer == MessageBoxResult.Cancel) return;
            if (answer == MessageBoxResult.Yes && !vm.ApplyAllChanges()) return;
        }

        _exiting = true;
        vm.Shutdown();
        _tray.Dispose();
        Close();
        Application.Current.Shutdown();
    }
}
