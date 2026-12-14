namespace SyncSamurai.Core;

/// <summary>
/// A progress bar colour. It runs from <paramref name="Hex"/> to <paramref name="To"/> ("" = one colour).
/// "Light" and "Dark" say in which looks it can be seen, and so is offered.
/// </summary>
public sealed record BarColor(string Id, string Name, string Hex, bool Light = true, bool Dark = true, string To = "");

public static class BarColors
{
    /// <summary>"" is the look's own colour. Ids are saved in the settings: add new ones, don't rename.</summary>
    public static IReadOnlyList<BarColor> All { get; } = new BarColor[]
    {
        new("", "Same as the look", ""), new("Green", "Emerald green", "#00A843", To: "#35F07A"),
        new("NeonGreen", "Neon green", "#17D900", To: "#C6FF00"), new("Yellow", "Golden yellow", "#FFB300", To: "#FFF200"),
        new("Orange", "Blaze orange", "#FF4D00", To: "#FFB800"), new("Red", "Ruby red", "#D8002E", To: "#FF5C6C"),
        new("Pink", "Hot pink", "#F0007C", To: "#FF7AD1"), new("Purple", "Electric purple", "#6A1BFF", To: "#D44CFF"),
        new("Teal", "Aqua teal", "#00A99D", To: "#27F5D0"), new("Blue", "Electric blue", "#0057FF", To: "#00CFFF"),
        new("White", "White", "#FFFFFF", Light: false), new("Gray", "Gray", "#8C939D"), new("DarkGray", "Dark gray", "#5E656E"),
        new("Black", "Black", "#000000", Dark: false),
    };

    /// <summary>The ones offered in a light or a dark look.</summary>
    public static IEnumerable<BarColor> For(bool dark) => All.Where(c => dark ? c.Dark : c.Light);
}

/// <summary>A gradient from one colour to another.</summary>
public sealed record Blend(string From, string To);

/// <summary>
/// A colour theme beyond plain light and dark. Light themes put dark text on light backgrounds, dark themes light text
/// on dark ones, on every gradient from end to end; ColorThemeTests holds each theme to that.
/// </summary>
public sealed record ColorTheme(
    string Id, string Name, bool Dark,
    string Accent,          // accent coloured text and lines
    Blend Button,           // main buttons and ticks; always carries white text
    Blend Window, Blend Header, Blend Sidebar,
    string Panel, string Hover, string Selection, string Border, string Text, string Dim);

public static class ColorThemes
{
    private const string Ink = "#1B1F24", InkDim = "#454D57";

    /// <summary>In the order the menus show them. Ids are saved in the settings: add new ones, don't rename.</summary>
    public static IReadOnlyList<ColorTheme> All { get; } = new ColorTheme[]
    {
        new("CrimsonWhite", "Crimson & White", false, "#A8182E", new("#C81E37", "#8E1226"),
            new("#FFFFFF", "#FFE3E7"), new("#FFD9DE", "#FFFFFF"), new("#FFE8EB", "#FFD3D9"),
            "#FFFFFF", "#FFE1E5", "#FFCDD4", "#EDB9C0", Ink, InkDim),
        new("SapphireWhite", "Sapphire & White", false, "#0B4FB3", new("#1565D8", "#0A3F8F"),
            new("#FFFFFF", "#E0EDFF"), new("#D4E6FF", "#FFFFFF"), new("#E6F0FF", "#CFE1FC"),
            "#FFFFFF", "#DFEBFD", "#C8DCFB", "#B4CBEA", Ink, InkDim),
        new("RedWhiteBlue", "Red, White & Blue", false, "#A8182E", new("#C81E37", "#1A4B9C"),
            new("#FFF0F1", "#EAF1FF"), new("#FFDCE0", "#DCE8FF"), new("#FFFFFF", "#DCE8FF"),
            "#FFFFFF", "#ECEFF8", "#FFD8DD", "#C3CBE0", Ink, InkDim),
        new("Sunrise", "Sunrise", false, "#9C3D00", new("#B84A00", "#B0175A"),
            new("#FFF6E5", "#FFE4EC"), new("#FFE2B8", "#FFD6E6"), new("#FFF0D6", "#FFDDE5"),
            "#FFFCF7", "#FFEBD2", "#FFD9C2", "#EBC3A6", Ink, "#4F4440"),
        new("Mint", "Mint & White", false, "#0B6B4F", new("#0C7A5A", "#0B5E73"),
            new("#FFFFFF", "#DDF5EA"), new("#CFF0E1", "#F4FFFA"), new("#E4F8EF", "#CBEEDD"),
            "#FFFFFF", "#DAF3E7", "#C2EBD9", "#AEDAC7", Ink, InkDim),
        new("CrimsonNight", "Crimson Night", true, "#FF8593", new("#B3172F", "#6E1038"),
            new("#26090F", "#14060A"), new("#4A0D18", "#22081C"), new("#330B14", "#1B070D"),
            "#2B0E15", "#471522", "#5E1A2A", "#66303C", "#FFF1F2", "#E3BCC2"),
        new("OceanDeep", "Ocean Deep", true, "#6FD3F5", new("#0F5FA8", "#0B6F6B"),
            new("#08182B", "#062426"), new("#0B2A4E", "#07383A"), new("#0A2038", "#072A30"),
            "#0E2338", "#163553", "#1C4668", "#2D5173", "#EEF7FF", "#B5CBDF"),
        new("RoyalPurple", "Royal Purple", true, "#CDB2FF", new("#6236B8", "#8E2A86"),
            new("#160F2B", "#24102B"), new("#2C1A5C", "#431346"), new("#1F1442", "#2C0F33"),
            "#211741", "#34245F", "#44307A", "#4D3B78", "#F5F0FF", "#C9BDE6"),
        new("Forest", "Emerald Forest", true, "#5CFFAE", new("#0A7D3C", "#006A72"),
            new("#062B1B", "#02101A"), new("#0B4A2C", "#05394A"), new("#083A24", "#041C22"),
            "#0A2519", "#10402B", "#145439", "#1F7A52", "#F1FFF7", "#BFE6D0"),
        new("Aurora", "Aurora", true, "#5CF2E0", new("#00707A", "#5B2BD6"),
            new("#04202A", "#170A33"), new("#06404A", "#2A1163"), new("#062F3A", "#1B0C42"),
            "#0C2233", "#123A50", "#1B3F66", "#2B6A80", "#F0FDFF", "#BEDDE8"),
        new("NeonNights", "Neon Nights", true, "#FF7AD9", new("#B8007A", "#4B24C8"),
            new("#1D0426", "#050A24"), new("#46064F", "#0A1658"), new("#2E0538", "#08103C"),
            "#200A33", "#381152", "#4A1768", "#7A2A8C", "#FFF2FC", "#E3BFE6"),
        new("SunsetBlaze", "Sunset Blaze", true, "#FFB45C", new("#B33C00", "#A8006B"),
            new("#2A0C04", "#22041C"), new("#511803", "#450733"), new("#3A1104", "#300526"),
            "#2E1109", "#471C0E", "#5C2414", "#8C3F22", "#FFF5EE", "#EDC6B2"),
        new("Tropical", "Tropical", false, "#00665F", new("#007A72", "#C0245C"),
            new("#F0FFFB", "#FFF0E6"), new("#B8F5E9", "#FFD9C9"), new("#D6FBF3", "#FFE6DA"),
            "#FFFFFF", "#D2F7EE", "#B5F0E3", "#8FDCCD", Ink, "#38464A"),
        new("Berry", "Berry Splash", false, "#8A0F78", new("#A8148C", "#5326C9"),
            new("#FFF2FB", "#EFEBFF"), new("#FFD3F1", "#DCD3FF"), new("#FFE4F6", "#E6E0FF"),
            "#FFFFFF", "#F8E1F6", "#EFCFF2", "#DCAEE0", Ink, "#46404F"),
    };

    public static ColorTheme? Find(string id) => All.FirstOrDefault(t => t.Id == id);

    /// <summary>Colours that say what happens to a file, strong enough for tinted backgrounds.</summary>
    public static IReadOnlyDictionary<string, string> StatusColors(bool dark) => dark ? DarkStatus : LightStatus;

    private static readonly Dictionary<string, string> LightStatus = new()
    {
        ["ToRight"] = "#0F5A25", ["ToLeft"] = "#084A9E", ["MoveBrush"] = "#5B2FB0", ["DeleteBrush"] = "#9E0C22",
        ["ConflictBrush"] = "#6E4400", ["NeutralBrush"] = "#4B535C", ["AutoBrush"] = "#5B2FB0", ["OkBrush"] = "#0F5A25",
        ["StopBrush"] = "#9E0C22", ["InfoBlue"] = "#084A9E", ["FolderIconBrush"] = "#7A5000",
    };

    private static readonly Dictionary<string, string> DarkStatus = new()
    {
        ["ToRight"] = "#6FE07C", ["ToLeft"] = "#8CCBFF", ["MoveBrush"] = "#D9B8FF", ["DeleteBrush"] = "#FF9B93",
        ["ConflictBrush"] = "#EBC057", ["NeutralBrush"] = "#BCC4CE", ["AutoBrush"] = "#D9B8FF", ["OkBrush"] = "#6FE07C",
        ["StopBrush"] = "#FF9EAA", ["InfoBlue"] = "#8CCBFF", ["FolderIconBrush"] = "#E8CB70",
    };

    /// <summary>WCAG contrast of two "#RRGGBB" colours: 1 (same) to 21 (black on white). Text wants 4.5 or more.</summary>
    public static double Contrast(string a, string b)
    {
        double x = Luminance(a), y = Luminance(b);
        return (Math.Max(x, y) + 0.05) / (Math.Min(x, y) + 0.05);
    }

    private static double Luminance(string hex)
    {
        double Channel(int at)
        {
            double c = Convert.ToInt32(hex.Substring(at, 2), 16) / 255.0;
            return c <= 0.03928 ? c / 12.92 : Math.Pow((c + 0.055) / 1.055, 2.4);
        }
        return 0.2126 * Channel(1) + 0.7152 * Channel(3) + 0.0722 * Channel(5);
    }
}
