using System.Diagnostics;
using System.IO;
using System.Windows;
using SyncSamurai.App.Infrastructure;
using SyncSamurai.Core;
using SyncSamurai.Core.Automation;

namespace SyncSamurai.App.Views;

public partial class SettingsWindow : Window
{
    private readonly AppPaths _paths;
    private readonly Func<AppSettings, AppSettings> _apply;
    private AppSettings _saved;      // what is saved right now
    private MailSettings _savedMail;
    private bool _closeChecked;

    private SettingsWindow(AppSettings settings, AppPaths paths, Func<AppSettings, AppSettings> apply)
    {
        S = settings;
        _saved = CopyOf(settings);
        _paths = paths;
        _apply = apply;
        NotifyIndex = (int)settings.Notify;
        CloseIndex = CloseIndexOf(settings);
        Mail = MailSettings.Load(paths);
        _savedMail = CopyOf(Mail);
        InitializeComponent();
        FillProgressColors();
        ShowPinStatus();
        Title = $"SyncSamurai Pro Settings  (v{SyncSamurai.Protocol.AppVersion.Text})";
        DataContext = this;
        if (Mail.ProtectedPassword is not null) MailHint.Text = "A password is saved. " + MailHint.Text;
        RefreshService();

        // Any edit anywhere in the window: work out again what isn't saved (after the binding has updated).
        void Changed(object _, RoutedEventArgs __) =>
            Dispatcher.BeginInvoke(RefreshDirty, System.Windows.Threading.DispatcherPriority.Background);
        AddHandler(System.Windows.Controls.Primitives.ToggleButton.CheckedEvent, (RoutedEventHandler)Changed);
        AddHandler(System.Windows.Controls.Primitives.ToggleButton.UncheckedEvent, (RoutedEventHandler)Changed);
        AddHandler(System.Windows.Controls.Primitives.TextBoxBase.TextChangedEvent, (RoutedEventHandler)Changed);
        AddHandler(System.Windows.Controls.Primitives.Selector.SelectionChangedEvent, (RoutedEventHandler)Changed);
        AddHandler(System.Windows.Controls.PasswordBox.PasswordChangedEvent, (RoutedEventHandler)Changed);
        Loaded += (_, _) => RefreshDirty();
    }

    public AppSettings S { get; }
    public int NotifyIndex { get; set; }
    /// <summary>Close Button Behavior: 0 = to the system tray, 1 = close completely, 2 = ask every time.</summary>
    public int CloseIndex { get; set; }
    private static int CloseIndexOf(AppSettings s) => !s.SkipCloseWarning ? 2 : s.CloseToTray ? 0 : 1;

    public IReadOnlyList<string> LookNames { get; } =
        new[] { "Match System Style", "Light", "Dark" }.Concat(ColorThemes.All.Select(t => t.Name)).ToList();

    /// <summary>0 = Match System Style, 1 = light, 2 = dark, then the colour themes. Changing it shows the look straight away (kept only if saved).</summary>
    public int ThemeIndex
    {
        get => (int)S.Theme;
        set
        {
            S.Theme = (ThemeChoice)Math.Clamp(value, 0, LookNames.Count - 1);
            ThemeManager.Apply(S.Theme, S.ProgressColor);
            FillProgressColors(); // which colours can be seen depends on light or dark
        }
    }

    private bool _fillingColors;

    private void FillProgressColors()
    {
        if (ProgressBox is null) return;
        var offered = BarColors.For(ThemeManager.IsDark).ToList();
        _fillingColors = true;
        ProgressBox.ItemsSource = offered.Select(c => c.Name).ToList();
        ProgressBox.SelectedIndex = Math.Max(0, offered.FindIndex(c => c.Id == S.ProgressColor));
        _fillingColors = false;
    }

    private void ProgressBox_SelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        if (_fillingColors || ProgressBox.SelectedIndex < 0) return;
        S.ProgressColor = BarColors.For(ThemeManager.IsDark).ElementAt(ProgressBox.SelectedIndex).Id;
        ThemeManager.Apply(S.Theme, S.ProgressColor); // shown straight away, kept only if saved
    }
    public MailSettings Mail { get; }

    /// <summary>Shows Settings. Each section can be saved on its own; every save goes through <paramref name="apply"/>.</summary>
    /// <returns>True if the user asked to uninstall SyncSamurai.</returns>
    public static bool Edit(AppSettings settings, AppPaths paths, Func<AppSettings, AppSettings> apply)
    {
        var w = new SettingsWindow(settings, paths, apply);
        if (Application.Current.MainWindow is { IsVisible: true } owner) w.Owner = owner;
        w.ShowDialog();
        return w.UninstallRequested;
    }

    private static T CopyOf<T>(T value) =>
        System.Text.Json.JsonSerializer.Deserialize<T>(System.Text.Json.JsonSerializer.Serialize(value, JobStore.Json), JobStore.Json)!;

    // ---------- what isn't saved yet ----------

    private bool LookDirtyNow => S.Theme != _saved.Theme || S.ProgressColor != _saved.ProgressColor;
    private bool CloseDirtyNow => CloseIndex != CloseIndexOf(_saved);
    private bool BackgroundDirtyNow => S.StartWithWindows != _saved.StartWithWindows ||
                                       S.AutomationPaused != _saved.AutomationPaused || S.MaxParallelJobs != _saved.MaxParallelJobs;
    private bool NotifyDirtyNow => NotifyIndex != (int)_saved.Notify || S.KeepLogsDays != _saved.KeepLogsDays;
    private bool MailDirtyNow => Mail.Host.Trim() != _savedMail.Host || Mail.Port != _savedMail.Port || Mail.User.Trim() != _savedMail.User ||
                                 Mail.UseSsl != _savedMail.UseSsl || Mail.From.Trim() != _savedMail.From || MailPassword.Password.Length > 0;

    private List<string> DirtySections()
    {
        var list = new List<string>();
        if (LookDirtyNow) list.Add("Appearance");
        if (BackgroundDirtyNow) list.Add("Windows Startup");
        if (CloseDirtyNow) list.Add("Close Button Behavior");
        if (NotifyDirtyNow) list.Add("Notifications and Logs");
        if (MailDirtyNow) list.Add("Email");
        return list;
    }

    private void RefreshDirty()
    {
        static Visibility V(bool b) => b ? Visibility.Visible : Visibility.Collapsed;
        LookDirty.Visibility = LookSaveBar.Visibility = V(LookDirtyNow);
        BackgroundDirty.Visibility = BackgroundSaveBar.Visibility = V(BackgroundDirtyNow);
        NotifyDirty.Visibility = NotifySaveBar.Visibility = V(NotifyDirtyNow);
        MailDirty.Visibility = MailSaveBar.Visibility = V(MailDirtyNow);
        CloseDirty.Visibility = CloseSaveBar.Visibility = V(CloseDirtyNow);
        var dirty = DirtySections();
        SaveAllButton.IsEnabled = dirty.Count > 0;
        StatusText.Text = dirty.Count == 0 ? "No unsaved changes." : "Not saved yet: " + string.Join(", ", dirty);
    }

    // ---------- saving, a section at a time ----------

    private void Commit()
    {
        _saved = _apply(CopyOf(_saved));
        if (S.StartWithWindows != _saved.StartWithWindows)
        {
            S.StartWithWindows = _saved.StartWithWindows; // Windows refused the change: show what is really set
            DataContext = null;
            DataContext = this;
        }
    }

    private void SaveLook()
    {
        (_saved.Theme, _saved.ProgressColor) = (S.Theme, S.ProgressColor);
        Commit();
    }

    private void SaveBackground()
    {
        S.MaxParallelJobs = Math.Clamp(S.MaxParallelJobs, 1, 8);
        _saved.StartWithWindows = S.StartWithWindows;
        _saved.AutomationPaused = S.AutomationPaused;
        _saved.MaxParallelJobs = S.MaxParallelJobs;
        Commit();
    }

    private void SaveClose()
    {
        _saved.CloseToTray = CloseIndex == 0;
        _saved.SkipCloseWarning = CloseIndex != 2;
        _saved.CloseChoiceMade = true;
        _saved.CloseAskedInstall = AppSettings.InstallStamp();   // chosen by hand: no first-time question
        S.CloseToTray = _saved.CloseToTray;
        S.SkipCloseWarning = _saved.SkipCloseWarning;
        S.CloseChoiceMade = true;
        Commit();
    }

    private void SaveNotify()
    {
        S.KeepLogsDays = Math.Clamp(S.KeepLogsDays, 1, 3650);
        S.Notify = (NotifyLevel)Math.Clamp(NotifyIndex, 0, 2);
        _saved.Notify = S.Notify;
        _saved.KeepLogsDays = S.KeepLogsDays;
        Commit();
    }

    private bool SaveMail()
    {
        if (!TryTakeMail(out string? problem))
        {
            MailSection.IsExpanded = true;
            ThemedBox.Show(this, problem, "Settings", MessageBoxButton.OK, MessageBoxImage.Warning);
            return false;
        }
        Mail.Save(_paths);
        _savedMail = CopyOf(Mail);
        if (MailPassword.Password.Length > 0)
        {
            MailPassword.Clear();
            if (!MailHint.Text.StartsWith("A password is saved.")) MailHint.Text = "A password is saved. " + MailHint.Text;
        }
        return true;
    }

    private void SaveLook_Click(object sender, RoutedEventArgs e) { SaveLook(); RefreshDirty(); }
    private void SaveBackground_Click(object sender, RoutedEventArgs e) { SaveBackground(); RefreshDirty(); }
    private void SaveClose_Click(object sender, RoutedEventArgs e) { SaveClose(); RefreshDirty(); }
    private void SaveNotify_Click(object sender, RoutedEventArgs e) { SaveNotify(); RefreshDirty(); }
    private void SaveMail_Click(object sender, RoutedEventArgs e) { SaveMail(); RefreshDirty(); }

    /// <summary>Saves every section with changes. False if something couldn't be saved (the window then stays open).</summary>
    private bool SaveAll()
    {
        if (MailDirtyNow && !SaveMail()) return false;
        bool look = LookDirtyNow, background = BackgroundDirtyNow, notify = NotifyDirtyNow, close = CloseDirtyNow;
        if (look) (_saved.Theme, _saved.ProgressColor) = (S.Theme, S.ProgressColor);
        if (background) SaveBackground();   // each of these saves everything taken so far, the look included
        if (notify) SaveNotify();
        if (close) SaveClose();
        if (look && !background && !notify && !close) Commit();
        RefreshDirty();
        return true;
    }

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        if (!SaveAll()) return;
        _closeChecked = true;
        Close();
    }

    /// <summary>Leaving with unsaved changes: offer to save them now, or to leave without saving.</summary>
    protected override void OnClosing(System.ComponentModel.CancelEventArgs e)
    {
        base.OnClosing(e);
        if (_closeChecked || e.Cancel) return;
        var dirty = DirtySections();
        if (dirty.Count == 0) return;
        var answer = ThemedBox.Show(this,
            "You have changes that haven't been saved yet:\n\n  • " + string.Join("\n  • ", dirty) +
            "\n\nSave them now?\n\nYes: save and close.\nNo: close without saving (the changes are lost).\nCancel: go back to Settings.",
            "Unsaved changes", MessageBoxButton.YesNoCancel, MessageBoxImage.Warning, MessageBoxResult.Yes);
        if (answer == MessageBoxResult.Cancel || (answer == MessageBoxResult.Yes && !SaveAll()))
        {
            e.Cancel = true;
            return;
        }
        _closeChecked = true;
    }

    /// <summary>Tidies the e-mail fields and protects a newly typed password.</summary>
    private bool TryTakeMail([System.Diagnostics.CodeAnalysis.NotNullWhen(false)] out string? problem)
    {
        problem = null;
        Mail.Host = Mail.Host.Trim();
        Mail.From = Mail.From.Trim();
        Mail.User = Mail.User.Trim();
        if (Mail.Port is < 1 or > 65535) { problem = "The e-mail port must be between 1 and 65535 (usually 587 or 465)."; return false; }
        if (Mail.Host.Length > 0 && !RunHooks.LooksLikeEmail(Mail.From)) { problem = "Please enter a valid From address for e-mail."; return false; }
        if (MailPassword.Password.Length > 0) Mail.ProtectedPassword = Secrets.Protect(MailPassword.Password);
        if (Mail.User.Length == 0) Mail.ProtectedPassword = null;
        return true;
    }

    private async void TestMail_Click(object sender, RoutedEventArgs e)
    {
        if (!TryTakeMail(out string? problem)) { ThemedBox.Show(this, problem, "Email", MessageBoxButton.OK, MessageBoxImage.Warning); return; }
        string to = Mail.From;
        var button = (System.Windows.Controls.Button)sender;
        button.IsEnabled = false;
        try
        {
            await Task.Run(() => RunHooks.SendTest(Mail, to));
            ThemedBox.Show(this, $"A test email was sent to {to}.", "Email", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            ThemedBox.Show(this, "The test email could not be sent:\n\n" + (ex.InnerException?.Message ?? ex.Message), "Email",
                MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally { button.IsEnabled = true; }
    }

    /// <summary>True when Settings was closed to uninstall SyncSamurai.</summary>
    public bool UninstallRequested { get; private set; }

    private void ShowPinStatus() => PinStatus.Text = TaskbarPin.IsPinned()
        ? "SyncSamurai Pro is pinned to your taskbar."
        : "SyncSamurai Pro isn't pinned to your taskbar. Windows only lets you pin an app yourself, so this shows you how.";

    private void Updates_Click(object sender, RoutedEventArgs e)
    {
        if (Application.Current.MainWindow?.DataContext is ViewModels.MainViewModel vm) UpdateWindow.Show(this, vm);
    }

    private void DefaultFilters_Click(object sender, RoutedEventArgs e)
    {
        if (Application.Current.MainWindow?.DataContext is ViewModels.MainViewModel vm) DefaultFiltersWindow.Show(this, vm);
    }

    private void SoundFx_Click(object sender, RoutedEventArgs e)
    {
        if (Application.Current.MainWindow?.DataContext is ViewModels.MainViewModel vm) SoundFxWindow.Show(this, vm);
    }

    private void PinTaskbar_Click(object sender, RoutedEventArgs e)
    {
        TaskbarPin.Guide(this);
        ShowPinStatus();
    }

    private void Uninstall_Click(object sender, RoutedEventArgs e)
    {
        // Settings closes first (asking about unsaved changes as usual); the app then takes it from there.
        UninstallRequested = true;
        Close();
        if (IsVisible) UninstallRequested = false; // the user chose to stay in Settings
    }

    private void About_Click(object sender, RoutedEventArgs e)
    {
        ClickSound.Play();
        AboutDeveloperWindow.Show(this);
    }

    // ---------- start before sign-in (the background service) ----------

    private void RefreshService()
    {
        bool installed = ServiceSetup.IsInstalled();
        BeforeSignInBox.IsChecked = installed;
        BeforeSignInBox.IsEnabled = ServiceSetup.Available;
        ServiceStatusText.Text = ServiceSetup.Describe(_paths);
        ServiceReinstall.Visibility = installed && ServiceSetup.Available ? Visibility.Visible : Visibility.Collapsed;
    }

    private void BeforeSignIn_Click(object sender, RoutedEventArgs e)
    {
        if (BeforeSignInBox.IsChecked == true) ServiceSetup.Install(this, _paths);
        else ServiceSetup.Remove(this);
        RefreshService(); // the box always shows what is really set
    }

    private void ServiceReinstall_Click(object sender, RoutedEventArgs e)
    {
        ServiceSetup.Install(this, _paths);
        RefreshService();
    }
}
