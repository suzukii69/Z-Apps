using System.IO;
using System.Windows;
using SyncSamurai.Core;

namespace SyncSamurai.App.Infrastructure;

/// <summary>
/// "Pin SyncSamurai Pro to the taskbar" from Setup. Windows 10 and 11 don't let a program or installer pin itself (only the
/// user can), so Setup leaves a request behind, and the first time the window shows, SyncSamurai checks whether it's
/// pinned; if not, it says exactly where to click.
/// </summary>
public static class TaskbarPin
{
    /// <summary>True if a taskbar pin for SyncSamurai exists (pins are shortcuts in the user's "User Pinned\TaskBar" folder).</summary>
    public static bool IsPinned()
    {
        try
        {
            string? over = Environment.GetEnvironmentVariable("SYNCSAMURAI_PINNED_DIR");   // for tests only
            string dir = !string.IsNullOrEmpty(over) ? over : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                @"Microsoft\Internet Explorer\Quick Launch\User Pinned\TaskBar");
            return Directory.Exists(dir) && Directory.EnumerateFiles(dir, "*.lnk")
                .Any(PinnedShortcut.IsSyncSamurai);
        }
        catch { return false; }
    }

    /// <summary>
    /// Call once at start-up. Setup asks for the guided pin by writing this installation's stamp into pin-help.txt beside
    /// the program. (Not by a command-line argument: Windows would save that in the pin.) It is answered once per installation.
    /// </summary>
    public static void HandleSetupRequest(Window window, AppSettings settings, Action save, Action? afterwards = null, bool runPinHelp = true)
    {
        if (!runPinHelp || !Requested(settings, save))
        {
            afterwards?.Invoke();
            return;
        }
        if (window.IsVisible) Later(window, afterwards);
        else
        {
            void OnShown(object? s, DependencyPropertyChangedEventArgs e)
            {
                if (!window.IsVisible) return;
                window.IsVisibleChanged -= OnShown;
                Later(window, afterwards);
            }
            window.IsVisibleChanged += OnShown;
        }
    }

    private static bool Requested(AppSettings settings, Action save)
    {
        string stamp = AppSettings.InstallStamp();
        if (settings.PinHelpInstall == stamp) return false;
        try
        {
            string file = Path.Combine(AppContext.BaseDirectory, "pin-help.txt");
            if (!File.Exists(file) || File.ReadAllText(file).Trim() != stamp) return false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
        settings.PinHelpInstall = stamp;
        save();
        return true;
    }

    private static void Later(Window window, Action? afterwards) =>
        window.Dispatcher.BeginInvoke(() => ShowTip(window, autoClose: true, closed: afterwards), System.Windows.Threading.DispatcherPriority.ApplicationIdle);

    /// <summary>
    /// A small step-by-step window that watches the taskbar and ticks when the pin appears. (Windows doesn't allow a
    /// program or installer to pin itself; the user does the right-click, this shows exactly where.)
    /// </summary>
    /// <param name="autoClose">Right after Setup: the window goes away by itself after 30 seconds unless the user clicks it
    /// (to read more, or to close it); a click or key press keeps it open until they close it.</param>
    public static void ShowTip(Window owner, bool autoClose = false, Action? closed = null)
    {
        if (IsPinned()) { closed?.Invoke(); return; }
        var win = new Window
        {
            Title = "Pin SyncSamurai Pro to the taskbar", Width = 470, SizeToContent = SizeToContent.Height, ResizeMode = ResizeMode.NoResize,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, ShowInTaskbar = false, Owner = owner.IsVisible ? owner : null,
            Topmost = true,
        };
        win.SetResourceReference(Window.BackgroundProperty, "WindowBg");
        win.SetResourceReference(Window.ForegroundProperty, "TextPrimary");
        var panel = new System.Windows.Controls.StackPanel { Margin = new Thickness(20) };
        panel.Children.Add(new System.Windows.Controls.TextBlock { Text = "Keep SyncSamurai Pro one click away", FontSize = 16, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 10) });
        panel.Children.Add(new System.Windows.Controls.TextBlock
        {
            TextWrapping = TextWrapping.Wrap, LineHeight = 24,
            Text = "1.  Look at the taskbar at the bottom of the screen: SyncSamurai Pro's icon (the red samurai) is there now.\n" +
                   "2.  Right-click that icon.\n" +
                   "3.  Choose \"Pin to taskbar\".",
        });
        var note = new System.Windows.Controls.TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 10, 0, 0),
            Text = "Windows only lets you pin an app yourself, so Setup can't do this last click for you. You can open these steps again any time from Preferences → Settings → Pin App to Taskbar." };
        note.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, "TextSecondary");
        panel.Children.Add(note);
        var status = new System.Windows.Controls.TextBlock { FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 14, 0, 0), Text = "Waiting for you to pin it…" };
        status.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, "Accent");
        panel.Children.Add(status);
        var close = new System.Windows.Controls.Button { Content = "I'll do it later", MinWidth = 110, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 16, 0, 0), IsCancel = true, IsDefault = true };
        close.SetResourceReference(FrameworkElement.StyleProperty, "SoftButton");
        close.Click += (_, _) => win.Close();
        panel.Children.Add(close);
        win.Content = panel;
        if (autoClose)
        {
            int left = 30;
            bool kept = false;
            var countdown = new System.Windows.Controls.TextBlock { FontSize = 12, Margin = new Thickness(0, 12, 0, 0), TextWrapping = TextWrapping.Wrap };
            countdown.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, "TextSecondary");
            panel.Children.Insert(panel.Children.IndexOf(close), countdown);
            void Show() => countdown.Text = kept ? "Kept open: close it whenever you're ready."
                                                 : $"This window closes by itself in {left} seconds. Click anywhere in it to keep it open.";
            Show();
            var auto = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
            auto.Tick += (_, _) =>
            {
                if (kept) { auto.Stop(); return; }
                left--;
                if (left <= 0) { auto.Stop(); win.Close(); return; }
                Show();
            };
            win.PreviewMouseDown += (_, _) => { kept = true; Show(); };
            win.PreviewKeyDown += (_, _) => { kept = true; Show(); };
            win.Closed += (_, _) => auto.Stop();
            auto.Start();
        }
        var timer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        timer.Tick += (_, _) =>
        {
            if (!IsPinned()) return;
            status.Text = "✓ Pinned. You're all set.";
            close.Content = "Done";
            timer.Stop();
        };
        timer.Start();
        win.Closed += (_, _) => { timer.Stop(); closed?.Invoke(); };
        win.Show();
    }

    /// <summary>Settings → "Pin App to Taskbar": says whether it's pinned, or how to pin it.</summary>
    public static void Guide(Window owner)
    {
        if (IsPinned())
        {
            ThemedBox.Show(owner, "SyncSamurai Pro is already pinned to your taskbar.\n\nTo remove it, right-click its taskbar icon and choose \"Unpin from taskbar\".",
                "Taskbar", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        ShowTip(owner);
    }
}
