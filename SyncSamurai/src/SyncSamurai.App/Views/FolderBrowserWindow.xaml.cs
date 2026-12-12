using System.Collections.ObjectModel;
using System.IO;
using System.Windows;
using SyncSamurai.App.Infrastructure;

namespace SyncSamurai.App.Views;

/// <summary>
/// "Browse": pick the drive or folder for one side of a job from a tree (This Computer → drives → folders), like GoodSync's
/// folder selection. A path can also be typed or pasted (network shares, drives found by label). Subfolders are chosen
/// afterwards in the checklist window (<see cref="FolderPickerWindow"/>).
/// </summary>
public partial class FolderBrowserWindow : Window
{
    private bool _settingPath;

    private FolderBrowserWindow(string title, string current)
    {
        InitializeComponent();
        Heading.Text = title;
        var computer = new BrowseNode("This Computer", "", "", "Disks mounted on this computer") { IsExpanded = true };
        foreach (var d in DriveInfo.GetDrives())
        {
            string label = "";
            try { label = d.IsReady ? d.VolumeLabel : ""; } catch { }
            string kind = d.DriveType switch
            {
                DriveType.Network => "Network drive", DriveType.Removable => "Removable disk", DriveType.CDRom => "Disc drive",
                DriveType.Ram => "RAM disk", _ => "Fixed disk",
            };
            computer.Add(new BrowseNode($"{d.Name.TrimEnd('\\')} {label}".TrimEnd(), d.Name, d.DriveType == DriveType.Network ? "" : "", kind));
        }
        var quick = new BrowseNode("Quick access", "", "", "Your own folders") { IsExpanded = false };
        foreach (var (name, folder) in new[]
                 {
                     ("Desktop", Environment.SpecialFolder.DesktopDirectory), ("Documents", Environment.SpecialFolder.MyDocuments),
                     ("Pictures", Environment.SpecialFolder.MyPictures), ("Music", Environment.SpecialFolder.MyMusic),
                     ("Videos", Environment.SpecialFolder.MyVideos),
                 })
        {
            string p = Environment.GetFolderPath(folder);
            if (p.Length > 0 && Directory.Exists(p)) quick.Add(new BrowseNode(name, p, "", p));
        }
        Tree.ItemsSource = new[] { quick, computer };
        SetPath(current);
        Loaded += (_, _) => PathBox.Focus();
    }

    /// <summary>The chosen full path, or null if cancelled.</summary>
    public static string? Choose(Window owner, string title, string current)
    {
        var w = new FolderBrowserWindow(title, current) { Owner = owner.IsVisible ? owner : null };
        return w.ShowDialog() == true ? w.PathBox.Text.Trim().Trim('"') : null;
    }

    private void SetPath(string p)
    {
        _settingPath = true;
        PathBox.Text = p;
        _settingPath = false;
        OkButton.IsEnabled = p.Trim().Length > 0;
    }

    private void Tree_SelectedItemChanged(object sender, RoutedPropertyChangedEventArgs<object> e)
    {
        if (e.NewValue is BrowseNode { Path.Length: > 0 } n) SetPath(n.Path);
    }

    private void PathBox_TextChanged(object sender, System.Windows.Controls.TextChangedEventArgs e)
    {
        if (!_settingPath) OkButton.IsEnabled = PathBox.Text.Trim().Length > 0;
    }

    private void NewFolder_Click(object sender, RoutedEventArgs e)
    {
        string parent = PathBox.Text.Trim().Trim('"');
        if (parent.Length == 0 || !Directory.Exists(parent))
        {
            ThemedBox.Show(this, "Select the folder to make the new folder in first.", "SyncSamurai", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        string? name = TextPrompt.Ask(this, "New folder", $"Name of the new folder inside\n{parent}", "New Folder", "Create",
            s => s.Length == 0 || s.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ? "Please type a folder name without \\ / : * ? \" < > |."
                 : Directory.Exists(Path.Combine(parent, s)) ? "That folder already exists." : null);
        if (name is null) return;
        try
        {
            string full = Path.Combine(parent, name);
            Directory.CreateDirectory(full);
            if (Tree.SelectedItem is BrowseNode sel) sel.Reload(full);
            SetPath(full);
        }
        catch (Exception ex)
        {
            ThemedBox.Show(this, "The folder couldn't be created:\n\n" + ex.Message, "SyncSamurai", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void Ok_Click(object sender, RoutedEventArgs e) => DialogResult = true;

    private void Tree_MouseWheel(object sender, System.Windows.Input.MouseWheelEventArgs e)
    {
        var sv = FindScroller(Tree);
        if (sv is null) return;
        sv.ScrollToVerticalOffset(sv.VerticalOffset - Math.Sign(e.Delta) * Math.Max(1, Math.Abs(e.Delta) / 120.0) * 52);
        e.Handled = true;
    }

    private static System.Windows.Controls.ScrollViewer? FindScroller(DependencyObject d)
    {
        for (int i = 0; i < System.Windows.Media.VisualTreeHelper.GetChildrenCount(d); i++)
        {
            var c = System.Windows.Media.VisualTreeHelper.GetChild(d, i);
            if (c is System.Windows.Controls.ScrollViewer sv) return sv;
            if (FindScroller(c) is { } r) return r;
        }
        return null;
    }
}

/// <summary>One drive or folder in the browse tree. Subfolders are read when the node is opened.</summary>
public sealed class BrowseNode : ObservableObject
{
    private bool _expanded, _selected, _loaded;

    public BrowseNode(string name, string path, string glyph, string comment)
    {
        Name = name; Path = path; Glyph = glyph; Comment = comment;
    }

    public string Name { get; }
    public string Path { get; }
    public string Glyph { get; }
    public string Comment { get; }
    public ObservableCollection<BrowseNode> Children { get; } = new();

    public void Add(BrowseNode child) => Children.Add(child);

    public bool IsSelected { get => _selected; set => Set(ref _selected, value); }

    public bool IsExpanded
    {
        get => _expanded;
        set
        {
            if (!Set(ref _expanded, value) || !value) return;
            EnsureLoaded();
        }
    }

    /// <summary>Drives (and the "Quick access" folders) show an arrow until opened; real folders are listed then.</summary>
    private void EnsureLoaded()
    {
        if (_loaded || Path.Length == 0) return;
        _loaded = true;
        Children.Clear();
        Children.Add(new BrowseNode("Loading…", "", "", ""));
        string path = Path;
        Task.Run(() => ListSubfolders(path)).ContinueWith(t =>
        {
            Children.Clear();
            if (t.Result is null) Children.Add(new BrowseNode("This folder can't be read right now.", "", "", ""));
            else foreach (var (n, p) in t.Result) Children.Add(Folder(n, p));
        }, TaskScheduler.FromCurrentSynchronizationContext());
    }

    private static BrowseNode Folder(string name, string path)
    {
        var n = new BrowseNode(name, path, "", "");
        n.Children.Add(new BrowseNode("Loading…", "", "", ""));   // so the expand arrow shows
        return n;
    }

    /// <summary>After a folder was made inside this one: list it again so the new one shows.</summary>
    public void Reload(string newlyMade)
    {
        _loaded = false;
        if (_expanded) EnsureLoaded();
        else { Children.Clear(); Children.Add(new BrowseNode("Loading…", "", "", "")); }
    }

    private static List<(string, string)>? ListSubfolders(string path)
    {
        try
        {
            return new DirectoryInfo(path).EnumerateDirectories()
                .Where(d => !d.Name.Equals("$RECYCLE.BIN", StringComparison.OrdinalIgnoreCase)
                            && !d.Name.Equals("System Volume Information", StringComparison.OrdinalIgnoreCase))
                .OrderBy(d => d.Name, StringComparer.CurrentCultureIgnoreCase)
                .Select(d => (d.Name, d.FullName)).ToList();
        }
        catch { return null; }
    }
}
