using System.Collections.ObjectModel;
using System.IO;
using System.Windows;
using System.Windows.Threading;
using SyncSamurai.App.Infrastructure;
using SyncSamurai.Core;
using SyncSamurai.Core.Scanning;

namespace SyncSamurai.App.Views;

/// <summary>What was chosen for one side of a job: the folder, the subfolders left out, and whether hidden items are skipped.</summary>
public sealed record FolderChoice(string Path, HashSet<string> Excluded, bool SkipHidden, IReadOnlyList<string>? MoreTargets = null);

/// <summary>
/// The one place where a side's folder is chosen, like GoodSync's folder selection: on the left a tree (This Computer →
/// drives → folders) or a typed/pasted path (network shares, drives found by label); on the right the folders inside it,
/// each with a tick box. Unticked folders become exclude rules (see <see cref="FolderRules"/>).
/// </summary>
public partial class FolderBrowserWindow : Window
{
    private bool _settingPath;
    private readonly HashSet<string> _excludedBefore;
    private readonly bool _skipHiddenBefore;
    private readonly Dictionary<string, FolderTree> _trees = new(StringComparer.OrdinalIgnoreCase);   // ticks made per folder
    private FolderTree? _ticks;
    private readonly BrowseNode _computer;
    private readonly DispatcherTimer _typing = new() { Interval = TimeSpan.FromMilliseconds(400) };

    private FolderBrowserWindow(string title, string current, HashSet<string> excluded, bool skipHidden)
    {
        InitializeComponent();
        _excludedBefore = excluded;
        _skipHiddenBefore = skipHidden;
        HiddenBox.IsChecked = skipHidden;
        _typing.Tick += (_, _) => { _typing.Stop(); ShowTicks(); };
        Closed += (_, _) => _typing.Stop();
        Heading.Text = title;
        // Ticking on the right takes the focus from the tree; keep the selected place readable in the app's colours.
        Tree.Resources[SystemColors.InactiveSelectionHighlightBrushKey] = FindResource("HoverBg");
        Tree.Resources[SystemColors.InactiveSelectionHighlightTextBrushKey] = FindResource("TextPrimary");
        var computer = _computer = new BrowseNode("This Computer", "", "", "Disks mounted on this computer") { IsExpanded = true };
        foreach (var d in DriveInfo.GetDrives())
        {
            string label = VolumePath.LabelOf(d) ?? "";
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
        ShowTicks();
        Loaded += (_, _) => PathBox.Focus();
    }

    /// <summary>The chosen folder and ticks, or null if cancelled.</summary>
    /// <param name="targets">Given when the first target of a backup is chosen: "This Computer" and "Quick access" then list
    /// what they hold with tick boxes, and several can be taken at once.</param>
    public static FolderChoice? Choose(Window owner, string title, string current, IEnumerable<string> excludeLines, bool skipHidden,
        TargetPicks? targets = null)
    {
        var w = new FolderBrowserWindow(title, current, FolderRules.Excluded(excludeLines), skipHidden) { Owner = owner.IsVisible ? owner : null };
        if (targets is not null) w.AllowSeveralTargets(targets);
        if (w.ShowDialog() != true) return null;
        if (w._typing.IsEnabled) { w._typing.Stop(); w.ShowTicks(); }   // OK pressed right after typing
        if (w.SeveralChosen is { } ticked)
            return new FolderChoice(ticked[0], w._excludedBefore, w.HiddenBox.IsChecked == true, ticked.Skip(1).ToList());
        return new FolderChoice(w.CurrentPath, w._ticks?.Excluded ?? w._excludedBefore, w.HiddenBox.IsChecked == true);
    }

    private string CurrentPath => PathBox.Text.Trim().Trim('"');

    /// <summary>Lists the folders inside the chosen path with their tick boxes.</summary>
    private void ShowTicks()
    {
        if (ListsTargets) { ShowPickMode(true); ShowPickable(); return; }
        ShowPickMode(false);
        string path = CurrentPath;
        if (path.Length == 0) { _ticks = null; TickTree.ItemsSource = null; UpdateSummary(); return; }
        if (!_trees.TryGetValue(path, out var tree))
        {
            // A drive label ("[PHOTOS]:\...") is looked up; an unreachable folder just says so in the tree.
            string real = VolumePath.TryResolve(path) ?? path;
            tree = new FolderTree(real, _excludedBefore, UpdateSummary) { SkipHidden = HiddenBox.IsChecked == true };
            _trees[path] = tree;
            tree.LoadRoots();
        }
        else tree.SetSkipHidden(HiddenBox.IsChecked == true);
        _ticks = tree;
        TickTree.ItemsSource = tree.Roots;
        UpdateSummary();
    }

    private void UpdateSummary()
    {
        if (PickList.Visibility == Visibility.Visible) return;   // a folder list that finished loading late
        AllButton.IsEnabled = NoneButton.IsEnabled = _ticks?.RootsLoaded == true;
        if (CurrentPath.Length == 0) { Summary.Text = "Pick a drive or folder on the left to list what's inside it."; return; }
        int n = _ticks?.Excluded.Count ?? _excludedBefore.Count;
        Summary.Text = (n == 0 ? "All folders are included." : n == 1 ? "1 folder left out." : $"{n} folders left out.")
                       + " Folders that appear later are included automatically.";
    }

    private void Hidden_Click(object sender, RoutedEventArgs e) => _ticks?.SetSkipHidden(HiddenBox.IsChecked == true);
    private void SelectAll_Click(object sender, RoutedEventArgs e)
    {
        if (PickList.Visibility == Visibility.Visible) PickAll(); else _ticks?.SelectAll();
    }

    private void SelectNone_Click(object sender, RoutedEventArgs e)
    {
        if (PickList.Visibility == Visibility.Visible) PickNone(); else _ticks?.SelectNone();
    }

    private void SetPath(string p)
    {
        _settingPath = true;
        PathBox.Text = p;
        _settingPath = false;
        OkButton.IsEnabled = p.Trim().Length > 0;
    }

    /// <summary>A moment after the path changes (typing, or a click in the left tree), list its folders.</summary>
    private void ReloadTicksSoon()
    {
        _typing.Stop();
        _typing.Start();
    }

    private void Tree_SelectedItemChanged(object sender, RoutedPropertyChangedEventArgs<object> e)
    {
        if (e.NewValue is BrowseNode { Path.Length: > 0 } n) { SetPath(n.Path); ReloadTicksSoon(); }
        // Adding targets: "This Computer" and "Quick access" list what they hold, ready to tick.
        else if (_picks is not null && e.NewValue is BrowseNode { Children.Count: > 0 }) { SetPath(""); ReloadTicksSoon(); }
    }

    private void PathBox_TextChanged(object sender, System.Windows.Controls.TextChangedEventArgs e)
    {
        if (_settingPath) return;
        OkButton.IsEnabled = PathBox.Text.Trim().Length > 0;
        ReloadTicksSoon();
    }

    private void NewFolder_Click(object sender, RoutedEventArgs e)
    {
        string parent = PathBox.Text.Trim().Trim('"');
        if (parent.Length == 0 || !FolderThere.Now(parent))
        {
            ThemedBox.Show(this, "Select the folder to make the new folder in first.", "SyncSamurai Pro", MessageBoxButton.OK, MessageBoxImage.Information);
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
            _trees.Clear();
            ShowTicks();
        }
        catch (Exception ex)
        {
            ThemedBox.Show(this, "The folder couldn't be created:\n\n" + ex.Message, "SyncSamurai Pro", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void Ok_Click(object sender, RoutedEventArgs e) => DialogResult = true;

    /// <summary>One wheel notch moves about two rows, whatever the Windows "lines per notch" setting is.</summary>
    private void Tree_MouseWheel(object sender, System.Windows.Input.MouseWheelEventArgs e)
    {
        var sv = FindScroller((DependencyObject)sender);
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
