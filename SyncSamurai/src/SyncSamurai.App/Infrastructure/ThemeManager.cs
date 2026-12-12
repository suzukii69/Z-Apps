using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using Microsoft.Win32;

namespace SyncSamurai.App.Infrastructure;

/// <summary>Light, dark, or whatever Windows is set to ("Choose your app mode").</summary>
public enum ThemeChoice { System, Light, Dark }

/// <summary>
/// Swaps the colour palette (Themes/Light.xaml or Themes/Dark.xaml) and keeps title bars matching.
/// With <see cref="ThemeChoice.System"/> it follows Windows, including when the user changes it while the app runs.
/// </summary>
public static class ThemeManager
{
    private static ThemeChoice _choice = ThemeChoice.System;
    private static bool _hooked;

    public static bool IsDark { get; private set; }

    public static void Apply(ThemeChoice choice)
    {
        _choice = choice;
        if (!_hooked)
        {
            _hooked = true;
            SystemEvents.UserPreferenceChanged += (_, e) =>
            {
                if (e.Category is UserPreferenceCategory.General or UserPreferenceCategory.Color && _choice == ThemeChoice.System)
                    Application.Current?.Dispatcher.BeginInvoke(() => Apply(ThemeChoice.System));
            };
            // Every window gets a title bar that matches, as soon as it has a handle.
            EventManager.RegisterClassHandler(typeof(Window), FrameworkElement.LoadedEvent,
                new RoutedEventHandler((s, _) => SetTitleBar((Window)s, IsDark)));
        }

        bool dark = choice == ThemeChoice.Dark || (choice == ThemeChoice.System && WindowsUsesDarkApps());
        var app = Application.Current;
        if (app is null) return;
        var merged = app.Resources.MergedDictionaries;
        var palette = new ResourceDictionary
        {
            Source = new Uri($"pack://application:,,,/SyncSamurai;component/Themes/{(dark ? "Dark" : "Light")}.xaml"),
        };
        if (merged.Count > 0 && IsPalette(merged[0])) merged[0] = palette;
        else merged.Insert(0, palette);
        IsDark = dark;
        foreach (Window w in app.Windows) SetTitleBar(w, dark);
    }

    private static bool IsPalette(ResourceDictionary d) =>
        d.Source?.OriginalString.Contains("Light.xaml", StringComparison.OrdinalIgnoreCase) == true ||
        d.Source?.OriginalString.Contains("Dark.xaml", StringComparison.OrdinalIgnoreCase) == true;

    /// <summary>Windows' "Choose your app mode" (Settings → Personalization → Colors).</summary>
    public static bool WindowsUsesDarkApps()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            return key?.GetValue("AppsUseLightTheme") is int v && v == 0;
        }
        catch { return false; }
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);

    private static void SetTitleBar(Window w, bool dark)
    {
        try
        {
            var hwnd = new WindowInteropHelper(w).Handle;
            if (hwnd == IntPtr.Zero) return;
            int on = dark ? 1 : 0;
            // DWMWA_USE_IMMERSIVE_DARK_MODE: 20 on Windows 10 20H1 and later, 19 before that.
            if (DwmSetWindowAttribute(hwnd, 20, ref on, sizeof(int)) != 0)
                DwmSetWindowAttribute(hwnd, 19, ref on, sizeof(int));
        }
        catch { /* older Windows: title bar just stays light */ }
    }
}
