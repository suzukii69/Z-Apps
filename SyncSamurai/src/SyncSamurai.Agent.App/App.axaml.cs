using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.Threading;
using SyncSamurai.Core;

namespace SyncSamurai.AgentApp;

public sealed class App : Application
{
    public new const string Name = "SyncSamurai Pro - Sync Backup Agent";

    public static string Version { get; } =
        (typeof(App).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "").Split('+')[0];

    public static string Title => $"{Name} v{Version}";

    public static WindowIcon Icon()
    {
        using var s = Picture(".ico");
        return new WindowIcon(s);
    }

    /// <summary>The chosen logo: ".png" to show it, ".ico" for window and tray icons.</summary>
    public static Stream Picture(string kind, string? id = null) =>
        typeof(App).Assembly.GetManifestResourceStream("logo." + (id ?? Logos.Find(Appearance.Current.Logo)) + kind)!;

    /// <summary>Puts a newly chosen logo on the tray icon and the window.</summary>
    public void ShowLogo()
    {
        if (_tray is not null) _tray.Icon = Icon();
        _window?.ShowLogo();
    }

    public AgentLink Link { get; } = new();

    private IClassicDesktopStyleApplicationLifetime _desktop = null!;
    private MainWindow _window = null!;
    private TrayIcon? _tray;
    private DispatcherTimer? _watch;
    private Bubble? _bubble;
    private bool _exiting, _toldAboutTray;

    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
        if (!GlassSupported)
            // The flat look: one colour, no shine.
            foreach (var (key, colour) in new[] { ("BarRed", "#E00034"), ("BarGreen", "#00A843"), ("ThumbAcross", "#E00034"), ("ThumbDown", "#E00034") })
                Resources[key] = new SolidColorBrush(Color.Parse(colour));
        Appearance.Start(this);
    }

    /// <summary>No glass with high contrast, or over Remote Desktop.</summary>
    private bool GlassSupported =>
        PlatformSettings?.GetColorValues().ContrastPreference != ColorContrastPreference.High
        && !(OperatingSystem.IsWindows() && GetSystemMetrics(0x1000) != 0); // SM_REMOTESESSION

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int index);

    public override void OnFrameworkInitializationCompleted()
    {
        _desktop = (IClassicDesktopStyleApplicationLifetime)ApplicationLifetime!;
        _desktop.ShutdownMode = ShutdownMode.OnExplicitShutdown; // closing the window leaves the tray icon
        _window = new MainWindow(this);
        _window.Closing += (_, e) =>
        {
            if (_exiting || e.CloseReason is WindowCloseReason.OSShutdown or WindowCloseReason.ApplicationShutdown) return;
            e.Cancel = true;
            _window.Hide();
            if (!_toldAboutTray) Bubble(Name, "Still running here, by the clock. Use the icon to open it again or to exit.");
            _toldAboutTray = true;
        };
        if (Program.Demo is { } picture)
        {
            _window.Show();
            _window.RunDemo(picture, () => { _exiting = true; _desktop.Shutdown(); });
        }
        else
        {
            AgentLink.StartAgent();
            BuildTray();
            HoldSignOut();
            if (!Program.Background) _window.Show();
            _window.Start();
            if (Program.Background && TipWanted())
                Dispatcher.UIThread.Post(() => Bubble(Name + " is running", "It backs up this computer to your SyncSamurai Pro PC. Click to open it."), DispatcherPriority.Background);
            _watch = new DispatcherTimer(TimeSpan.FromSeconds(1), DispatcherPriority.Background, (_, _) => Watch());
            _watch.Start();
        }
        base.OnFrameworkInitializationCompleted();
    }

    public void Open()
    {
        _window.Show();
        if (_window.WindowState == WindowState.Minimized) _window.WindowState = WindowState.Normal;
        _window.Activate();
    }

    public bool WindowOutOfView => !_window.IsVisible || _window.WindowState == WindowState.Minimized || !_window.IsActive;

    public void Bubble(string title, string text)
    {
        _bubble?.Close();
        _bubble = new Bubble(title, text, Open);
        _bubble.Show();
    }

    private void BuildTray()
    {
        var menu = new NativeMenu();
        void Add(NativeMenu to, string header, Action click)
        {
            var item = new NativeMenuItem(header);
            item.Click += (_, _) => click();
            to.Add(item);
        }
        Add(menu, "Open " + Name, Open);
        Add(menu, "Back up now", _window.BackUpNow);
        Add(menu, "Pause or resume", _window.TogglePause);
        Add(menu, "Stop the running backup", _window.StopRun);
        Add(menu, "Pause or resume all automatic jobs", _window.ToggleAutomation);
        Add(menu, "Cancel a pending shutdown or restart", _window.CancelPower);
        menu.Add(new NativeMenuItemSeparator());
        Add(menu, "Settings…", () => { Open(); _window.OpenSettings(null); });
        Add(menu, "Notifications and Logs…", () => { Open(); _window.OpenSettings("NotifySection"); });
        menu.Add(new NativeMenuItemSeparator());
        Add(menu, "Exit (stop the agent)", Exit);
        _tray = new TrayIcon { Icon = Icon(), ToolTipText = Title, Menu = menu };
        _tray.Clicked += (_, _) => Open();
        TrayIcon.SetIcons(this, new TrayIcons { _tray });
    }

    /// <summary>Jobs set to run "when I sign out or shut down": the computer is kept waiting until they are done.</summary>
    private void HoldSignOut()
    {
        // Asked before the background agent is, so it is still there to do the copying.
        if (OperatingSystem.IsWindows()) SetProcessShutdownParameters(0x3FF, 0);
        _desktop.ShutdownRequested += (_, _) =>
        {
            if (_exiting || _window.SignOutJobs == 0) return;
            IntPtr window = OperatingSystem.IsWindows() ? _window.TryGetPlatformHandle()?.Handle ?? IntPtr.Zero : IntPtr.Zero;
            if (window != IntPtr.Zero) ShutdownBlockReasonCreate(window, "SyncSamurai Pro is backing up before you sign out…");
            try { Task.Run(() => Link.PostAsync("/api/signout")).Wait(TimeSpan.FromMinutes(15)); }
            catch (AggregateException) { /* the agent isn't answering: don't hold the computer for it */ }
            finally { if (window != IntPtr.Zero) ShutdownBlockReasonDestroy(window); }
        };
    }

    [DllImport("kernel32.dll")]
    private static extern bool SetProcessShutdownParameters(uint level, uint flags);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool ShutdownBlockReasonCreate(IntPtr window, string reason);
    [DllImport("user32.dll")]
    private static extern bool ShutdownBlockReasonDestroy(IntPtr window);

    public void Exit()
    {
        _exiting = true;
        AgentLink.Command("stop");
        if (_tray is not null) _tray.IsVisible = false;
        _desktop.Shutdown();
    }

    // "ShowStartTip" in agent.json: on unless switched off.
    private static bool TipWanted()
    {
        try
        {
            string file = Path.Combine(AgentLink.Folder, "agent.json");
            return !File.Exists(file) || !Regex.IsMatch(File.ReadAllText(file), "\"ShowStartTip\"\\s*:\\s*false");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return true; }
    }

    private void Watch()
    {
        // A second start asks for the window.
        if (File.Exists(Program.ShowFile))
        {
            try { File.Delete(Program.ShowFile); } catch (IOException) { }
            Open();
        }
        if (OperatingSystem.IsWindows()) TakeUninstallRequest();
    }

    /// <summary>
    /// An agent started with Windows has no desktop, so it can't show the administrator approval itself: it leaves
    /// "keep", "copy" or "remove" (plus " all" for every account) here, and the uninstaller runs from this program.
    /// </summary>
    private async void TakeUninstallRequest()
    {
        string text, file = Path.Combine(AgentLink.Folder, "uninstall-request");
        try
        {
            if (!File.Exists(file)) return;
            bool fresh = DateTime.UtcNow - File.GetLastWriteTimeUtc(file) < TimeSpan.FromMinutes(1);
            text = File.ReadAllText(file).Trim();
            File.Delete(file);               // tells the agent the request was taken
            if (!fresh) return;
        }
        catch (IOException) { return; }      // still being written: next tick
        var m = Regex.Match(text, "^(keep|copy|remove)( all)?$");
        if (!m.Success) return;
        string script = Path.Combine(AppContext.BaseDirectory, "Uninstall-Agent.ps1");
        // When it works, the uninstaller ends this program too; only a failure is left to report.
        using var p = Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe"),
            $"-NoProfile -ExecutionPolicy Bypass -File \"{script}\" -Settings {m.Groups[1].Value} -Quiet" + (m.Groups[2].Success ? " -AllAccounts" : ""))
        { UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = Path.GetTempPath() });
        if (p is null) return;
        await p.WaitForExitAsync();
        if (p.ExitCode == 0) return;
        Open();
        await Dialogs.Message(_window, "The agent was not removed. If Windows asked for approval, choose Yes and try again.");
    }
}
