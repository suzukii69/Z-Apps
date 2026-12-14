using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Styling;
using SyncSamurai.Core;

namespace SyncSamurai.AgentApp;

/// <summary>
/// The window's look, with the choices of the PC app: follow the system, light, dark or one of its colour themes, and a
/// colour for the progress bars. Kept in appearance.json beside the agent's settings.
/// </summary>
public static class Appearance
{
    public sealed record Choice(string Look = "System", string Bars = "", string Logo = "");

    private static readonly string[] BarKeys = ["BarRed", "BarGreen", "ThumbAcross", "ThumbDown"];
    private static readonly Dictionary<string, object> Own = new();

    public static Choice Current { get; private set; } = new();

    private static string FileOf => Path.Combine(AgentLink.Folder, "appearance.json");

    /// <summary>Keeps the look's own bar brushes, then applies what was chosen last.</summary>
    public static void Start(Application app)
    {
        foreach (var key in BarKeys)
            if (app.Resources.TryGetResource(key, null, out var brush) && brush is not null) Own[key] = brush;
        try { Current = JsonSerializer.Deserialize<Choice>(File.ReadAllText(FileOf)) ?? new(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { }
        Apply(app);
    }

    public static void Set(Choice choice)
    {
        Current = choice;
        Apply(Application.Current!);
        try
        {
            Directory.CreateDirectory(AgentLink.Folder);
            File.WriteAllText(FileOf, JsonSerializer.Serialize(choice));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* kept until the window closes */ }
    }

    public static bool IsDark => Application.Current?.ActualThemeVariant == ThemeVariant.Dark;

    private static void Apply(Application app)
    {
        var theme = ColorThemes.Find(Current.Look ?? "");
        app.RequestedThemeVariant = theme is { } t0 ? (t0.Dark ? ThemeVariant.Dark : ThemeVariant.Light)
            : Current.Look == "Light" ? ThemeVariant.Light : Current.Look == "Dark" ? ThemeVariant.Dark : ThemeVariant.Default;

        var r = app.Resources;
        string[] painted = ["WindowBg", "PanelBg", "PanelBorder", "SidebarBg", "HeaderBg", "TextPrimary", "TextSecondary", "Accent", "AccentFill",
            "SystemAccentColor", "SystemAccentColorLight1", "SystemAccentColorLight2", "SystemAccentColorLight3",
            "SystemAccentColorDark1", "SystemAccentColorDark2", "SystemAccentColorDark3"];
        foreach (var key in painted) r.Remove(key);   // back to the plain light or dark palette
        foreach (var (key, brush) in Own) r[key] = brush;

        if (theme is not null)
        {
            r["WindowBg"] = Fade(theme.Window.From, theme.Window.To, 1, 1);
            r["HeaderBg"] = Fade(theme.Header.From, theme.Header.To, 1, 0);
            r["SidebarBg"] = Fade(theme.Sidebar.From, theme.Sidebar.To, 0, 1);
            r["PanelBg"] = Solid(theme.Panel);
            r["PanelBorder"] = Solid(theme.Border);
            r["TextPrimary"] = Solid(theme.Text);
            r["TextSecondary"] = Solid(theme.Dim);
            r["Accent"] = Solid(theme.Accent);
            r["AccentFill"] = Fade(theme.Button.From, theme.Button.To, 1, 1);
            foreach (var key in painted.Where(k => k.StartsWith("SystemAccentColor"))) r[key] = Color.Parse(theme.Button.From);
            var vivid = theme.Dark ? (theme.Button.From, theme.Accent) : (theme.Button.From, theme.Button.To);
            foreach (var key in BarKeys) r[key] = Fade(vivid.Item1, vivid.Item2, 1, 0);
        }
        if (BarColors.All.FirstOrDefault(c => c.Id == Current.Bars && c.Hex.Length > 0) is { } bar)
            r["BarRed"] = r["BarGreen"] = bar.To.Length > 0 ? Fade(bar.Hex, bar.To, 1, 0) : Solid(bar.Hex);
    }

    private static SolidColorBrush Solid(string hex) => new(Color.Parse(hex));

    private static LinearGradientBrush Fade(string from, string to, double x, double y) => new()
    {
        StartPoint = RelativePoint.TopLeft,
        EndPoint = new RelativePoint(x, y, RelativeUnit.Relative),
        GradientStops = { new GradientStop(Color.Parse(from), 0), new GradientStop(Color.Parse(to), 1) },
    };

    /// <summary>The menu entries, laid out as in the PC app: the three looks, then themes and bar colours.</summary>
    public static List<Control> Menu()
    {
        MenuItem Item(string header, bool chosen, Action click)
        {
            var item = new MenuItem { Header = header, Icon = chosen ? new TextBlock { Text = "✔" } : null };
            item.Click += (_, _) => click();
            return item;
        }
        MenuItem Look(string id, string header) => Item(header, Current.Look == id, () => Set(Current with { Look = id }));
        var themes = new MenuItem { Header = "Color themes" };
        foreach (var t in ColorThemes.All) themes.Items.Add(Look(t.Id, t.Name));
        var bars = new MenuItem { Header = "Progress bar color" };
        foreach (var item in BarMenu()) bars.Items.Add(item);
        return [Look("System", "Look: Match System Style"), Look("Light", "Look: light"), Look("Dark", "Look: dark"), themes, bars];
    }

    /// <summary>Each logo with a small picture of itself; the one in use is ticked.</summary>
    public static List<MenuItem> LogoMenu()
    {
        var list = new List<MenuItem>();
        var groups = new Dictionary<string, MenuItem>();
        string current = Logos.Find(Current.Logo);
        foreach (var logo in Logos.All)
        {
            using var s = App.Picture(".png", logo.Id);
            // The picture goes in the header: a menu's own icon slot is too small to tell the logos apart.
            var line = new StackPanel { Orientation = Avalonia.Layout.Orientation.Horizontal, Spacing = 10 };
            line.Children.Add(new Image { Source = Bitmap.DecodeToWidth(s, 80), Width = 40, Height = 40 });
            line.Children.Add(new TextBlock
            {
                Text = (logo.Id == current ? "✔  " : "") + logo.Name, VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center,
            });
            var item = new MenuItem { Header = line };
            item.Click += (_, _) => { Set(Current with { Logo = logo.Id }); ((App)Application.Current!).ShowLogo(); };
            if (logo.Group.Length == 0) list.Add(item);
            else
            {
                if (!groups.TryGetValue(logo.Group, out var group)) list.Add(group = groups[logo.Group] = new MenuItem { Header = logo.Group });
                group.Items.Add(item);
            }
        }
        return list;
    }

    public static List<MenuItem> BarMenu() => BarColors.For(IsDark).Select(c =>
    {
        var item = new MenuItem { Header = c.Name, Icon = Current.Bars == c.Id ? new TextBlock { Text = "✔" } : null };
        item.Click += (_, _) => Set(Current with { Bars = c.Id });
        return item;
    }).ToList();
}
