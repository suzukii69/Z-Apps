using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using Microsoft.Win32;
using System.Windows.Media;
using SyncSamurai.Core;

namespace SyncSamurai.App.Infrastructure;

/// <summary>Light, dark, or whatever Windows is set to ("Choose your app mode").</summary>
public enum ThemeChoice
{
    System, Light, Dark,
    // The colour themes: the same names as in ColorThemes.All, in the same order.
    CrimsonWhite, SapphireWhite, RedWhiteBlue, Sunrise, Mint, CrimsonNight, OceanDeep, RoyalPurple, Forest, Aurora, NeonNights, SunsetBlaze, Tropical, Berry,
}

/// <summary>
/// Swaps the colour palette (Themes/Light.xaml or Themes/Dark.xaml) and keeps title bars matching.
/// With <see cref="ThemeChoice.System"/> it follows Windows, including when the user changes it while the app runs.
/// </summary>
public static class ThemeManager
{
    private static ThemeChoice _choice = ThemeChoice.System;
    private static bool _hooked;

    public static bool IsDark { get; private set; }

    private static string _progress = "";

    public static void Apply(ThemeChoice choice, string progressColor)
    {
        _choice = choice;
        _progress = progressColor;
        if (!_hooked)
        {
            _hooked = true;
            SystemEvents.UserPreferenceChanged += (_, e) =>
            {
                if (e.Category is UserPreferenceCategory.General or UserPreferenceCategory.Color && _choice == ThemeChoice.System)
                    Application.Current?.Dispatcher.BeginInvoke(() => Apply(ThemeChoice.System, _progress));
            };
            // Every window gets a title bar that matches, as soon as it has a handle.
            EventManager.RegisterClassHandler(typeof(Window), FrameworkElement.LoadedEvent,
                new RoutedEventHandler((s, _) => SetTitleBar((Window)s, IsDark)));
        }

        var theme = ColorThemes.Find(choice.ToString());
        bool dark = theme?.Dark ?? (choice == ThemeChoice.Dark || (choice == ThemeChoice.System && WindowsUsesDarkApps()));
        var app = Application.Current;
        if (app is null) return;
        var merged = app.Resources.MergedDictionaries;
        var palette = new ResourceDictionary
        {
            Source = new Uri($"pack://application:,,,/SyncSamurai;component/Themes/{(dark ? "Dark" : "Light")}.xaml"),
        };
        if (theme is not null) Paint(palette, theme);
        PaintBars(palette, dark, GlassSupported);
        PaintGlass(palette, GlassSupported);
        if (merged.Count > 0 && IsPalette(merged[0])) merged[0] = palette;
        else merged.Insert(0, palette);
        IsDark = dark;
        foreach (Window w in app.Windows) SetTitleBar(w, dark);
    }

    /// <summary>Puts a colour theme over the light or dark palette.</summary>
    private static void Paint(ResourceDictionary p, ColorTheme t)
    {
        static Color C(string hex) => (Color)ColorConverter.ConvertFromString(hex);
        static Brush Solid(string hex) => Frozen(new SolidColorBrush(C(hex)));
        static Brush Fade(Blend b, double x, double y) =>
            Frozen(new LinearGradientBrush(C(b.From), C(b.To), new Point(0, 0), new Point(x, y)));
        static Brush Frozen(Brush b) { b.Freeze(); return b; }
        static string Shade(string hex, double by)
        {
            var c = C(hex);
            return $"#{(int)(c.R * by):X2}{(int)(c.G * by):X2}{(int)(c.B * by):X2}";
        }

        void Set(string colour, params string[] keys) { foreach (var k in keys) p[k] = Solid(colour); }

        p["WindowBg"] = Fade(t.Window, 1, 1);
        p["HeaderBg"] = Fade(t.Header, 1, 0);
        p["StatusBg"] = Fade(new(t.Header.To, t.Header.From), 1, 0);
        p["SidebarBg"] = Fade(t.Sidebar, 0, 1);
        p["GridHeaderBg"] = Fade(t.Sidebar, 1, 0);
        Set(t.Panel, "PanelBg", "InputBg", "PopupBg");
        Set(t.Window.From, "RowAlt");
        Set(t.Hover, "HoverBg", "HeaderHover");
        Set(t.Selection, "SelectionBg");
        Set(t.Border, "PanelBorder", "InputBorder", "HeaderDivider", "ScrollThumb");
        Set(t.Selection, "TrackBg");
        Set(t.Text, "TextPrimary", "HeaderFg");
        Set(t.Dim, "TextSecondary", "HeaderDim", "ScrollThumbHover");
        Set(t.Accent, "Accent", "InputHoverBorder");
        p["AccentColor"] = C(t.Accent);
        // Bars want to be vivid: in a dark theme they run into its bright accent, not only the deep button colours.
        p["BarLook"] = Fade(t.Dark ? new(t.Button.From, t.Accent) : t.Button, 1, 0);
        p["AccentFill"] = Fade(t.Button, 1, 1);
        p["AccentHover"] = Fade(new(Shade(t.Button.From, 0.88), Shade(t.Button.To, 0.88)), 1, 1);
        p["AccentPressed"] = Fade(new(Shade(t.Button.From, 0.75), Shade(t.Button.To, 0.75)), 1, 1);
        Set("#FFFFFF", "OnAccent");
        foreach (var (key, colour) in ColorThemes.StatusColors(t.Dark)) Set(colour, key);
    }

    /// <summary>
    /// Whether this PC can show the 3D glass look: not with high contrast, over Remote Desktop, or when Windows draws
    /// everything in software. Then bars are flat, in one colour.
    /// </summary>
    private static bool GlassSupported =>
        (RenderCapability.Tier >> 16) > 0 && !SystemParameters.HighContrast && !SystemParameters.IsRemoteSession;

    /// <summary>
    /// Progress bars in the chosen colour, or the look's own when none (or one that can't be seen) is chosen.
    /// Scroll bars take the look's own colour.
    /// </summary>
    private static void PaintBars(ResourceDictionary p, bool dark, bool glass)
    {
        var chosen = BarColors.For(dark).FirstOrDefault(c => c.Id == _progress && c.Hex.Length > 0);
        Brush? brush = null;
        if (chosen is not null)
        {
            var from = (Color)ColorConverter.ConvertFromString(chosen.Hex);
            brush = glass && chosen.To.Length > 0
                ? new LinearGradientBrush(from, (Color)ColorConverter.ConvertFromString(chosen.To), new Point(0, 0), new Point(1, 0))
                : new SolidColorBrush(from);
            brush.Freeze();
        }
        var look = glass && p.Contains("BarLook") ? p["BarLook"] : p["AccentFill"];
        p["ProgressFill"] = brush ?? look;
        p["FileProgressFill"] = brush ?? p["ToRight"];
        p["ScrollThumb"] = look;
        p["ScrollThumbHover"] = p["AccentHover"];
    }

    /// <summary>The shine, edge and hollow track laid over progress and scroll bars; all clear for the flat look.</summary>
    private static void PaintGlass(ResourceDictionary p, bool glass)
    {
        static Brush Ramp(bool glass, bool across, params (string Colour, double At)[] stops)
        {
            var b = new LinearGradientBrush { StartPoint = new Point(0, 0), EndPoint = across ? new Point(1, 0) : new Point(0, 1) };
            foreach (var (colour, at) in stops)
                b.GradientStops.Add(new GradientStop(glass ? (Color)ColorConverter.ConvertFromString(colour) : Colors.Transparent, at));
            b.Freeze();
            return b;
        }
        var shine = new[] { ("#D0FFFFFF", 0.0), ("#55FFFFFF", 0.45), ("#00FFFFFF", 0.5), ("#00000000", 0.7), ("#60000000", 1.0) };
        p["GlassShine"] = Ramp(glass, false, shine);
        p["GlassShineSide"] = Ramp(glass, true, shine);
        p["GlassEdge"] = Ramp(glass, false, ("#90FFFFFF", 0), ("#30FFFFFF", 0.5), ("#66000000", 1));
        p["GlassWell"] = Ramp(glass, false, ("#55000000", 0), ("#10000000", 0.5), ("#38FFFFFF", 1));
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
