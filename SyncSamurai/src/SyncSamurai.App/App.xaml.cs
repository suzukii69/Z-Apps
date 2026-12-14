using System.Security.Cryptography;
using System.Text;
using System.Windows;
using System.Windows.Threading;
using SyncSamurai.App.Infrastructure;
using SyncSamurai.Core;

namespace SyncSamurai.App;

public partial class App : Application
{
    private Mutex? _instanceMutex;
    private EventWaitHandle? _showSignal;

    /// <summary>Set with "--data-dir &lt;folder&gt;" to keep jobs/state/logs somewhere other than %LOCALAPPDATA%.</summary>
    public static string? DataDirOverride { get; private set; }

    /// <summary>"--minimized": start in the tray only (used when starting with Windows).</summary>
    public static bool StartMinimized { get; private set; }

    protected override void OnStartup(StartupEventArgs e)
    {
        int i = Array.FindIndex(e.Args, a => a.Equals("--data-dir", StringComparison.OrdinalIgnoreCase));
        if (i >= 0 && i + 1 < e.Args.Length) DataDirOverride = e.Args[i + 1];
        StartMinimized = e.Args.Any(a => a.Equals("--minimized", StringComparison.OrdinalIgnoreCase));
        DispatcherUnhandledException += OnUnhandled;
        Infrastructure.WheelFix.Install();
        base.OnStartup(e);

        // One SyncSamurai per data folder: a second launch just brings the running one forward.
        var paths = DataDirOverride is { } dd ? new AppPaths(dd) : AppPaths.Default();
        string key = "SyncSamurai-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(paths.DataDir.ToUpperInvariant())))[..16];
        _instanceMutex = new Mutex(true, @"Local\" + key, out bool first);
        if (!first)
        {
            try { EventWaitHandle.OpenExisting(@"Local\" + key + "-show").Set(); } catch { /* the other one is closing */ }
            Shutdown();
            return;
        }
        _showSignal = new EventWaitHandle(false, EventResetMode.AutoReset, @"Local\" + key + "-show");
        var listener = new Thread(() =>
        {
            while (_showSignal.WaitOne())
                Dispatcher.BeginInvoke(() => (MainWindow as MainWindow)?.ShowFromTray());
        }) { IsBackground = true, Name = "SingleInstanceListener" };
        listener.Start();

        bool firstRun = AppSettings.IsFirstRun(paths);
        var settings = AppSettings.Load(paths);
        if (firstRun) { settings.SetupGuidePending = true; settings.FirstJobOfferPending = true; }
        settings.LaunchCount = settings.LaunchCount == int.MaxValue ? 1 : settings.LaunchCount + 1;
        try { settings.Save(paths); } catch { /* read-only data folder: the count just doesn't advance */ }
        ThemeManager.Apply(settings.Theme, settings.ProgressColor);
        LogoManager.Apply(settings.Logo);
        var window = new MainWindow();
        // Setup asks running copies to stop their jobs and close before it updates the program files.
        UpdateSignals.ListenForQuit(() => Dispatcher.BeginInvoke(() => window.ExitForUpdate()));
        MainWindow = window;
        // Setup's "Pin to the taskbar" choice; on a first start it waits until the setup guide has been dealt with.
        // After the guide comes the taskbar-pin help; when that is done or skipped, the one-time offer to create a first job.
        // The window's own settings: it saves them again later, so what is noted elsewhere would be lost.
        var vm = (ViewModels.MainViewModel)window.DataContext;
        void PinHelp() => TaskbarPin.HandleSetupRequest(window, vm.Settings, vm.SaveUpdateSettings, () => window.OfferFirstJob(),
            runPinHelp: DataDirOverride is null);
        if (settings.SetupGuidePending && !StartMinimized) window.OfferSetupGuide(PinHelp);
        else PinHelp();
        if (!StartMinimized) window.Show();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _instanceMutex?.Dispose();
        Uninstaller.LaunchIfRequested();
        base.OnExit(e);
    }

    private static void OnUnhandled(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        ThemedBox.Show($"Something went wrong:\n\n{e.Exception.Message}", "SyncSamurai Pro",
            MessageBoxButton.OK, MessageBoxImage.Error);
        e.Handled = true;
    }
}
