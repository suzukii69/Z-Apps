using System.Collections.ObjectModel;
using System.IO;
using System.Windows;
using SyncSamurai.App.Infrastructure;
using SyncSamurai.Core;
using SyncSamurai.Core.Scanning;

namespace SyncSamurai.App.Views;

/// <summary>
/// "Choose folders": a tree of one side of a job where each folder has a tick box, like GoodSync's folder selection.
/// Unticked folders become exclude rules (see <see cref="FolderRules"/>). Subfolders load when a folder is opened.
/// </summary>
public partial class FolderPickerWindow : Window
{
    private readonly FolderTree _model;

    private FolderPickerWindow(string title, string rootPath, HashSet<string> excluded, bool skipHidden)
    {
        InitializeComponent();
        _model = new FolderTree(rootPath, excluded, UpdateSummary) { SkipHidden = skipHidden };
        HiddenBox.IsChecked = skipHidden;
        Heading.Text = title;
        Tree.ItemsSource = _model.Roots;
        _model.LoadRoots();
        UpdateSummary();
    }

    /// <summary>One wheel notch moves about two rows, whatever the Windows "lines per notch" setting is.</summary>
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

    /// <summary>Shows the chooser; returns the excluded folders (paths from the top folder) and whether hidden items are
    /// skipped, or null if cancelled.</summary>
    public static (HashSet<string> Excluded, bool SkipHidden)? Choose(Window owner, string title, string rootPath,
        IEnumerable<string> currentExcludeLines, bool skipHidden)
    {
        var w = new FolderPickerWindow(title, rootPath, FolderRules.Excluded(currentExcludeLines), skipHidden) { Owner = owner.IsVisible ? owner : null };
        return w.ShowDialog() == true ? (w._model.Excluded, w._model.SkipHidden) : null;
    }

    private void Hidden_Click(object sender, RoutedEventArgs e) => _model.SetSkipHidden(HiddenBox.IsChecked == true);

    private void UpdateSummary()
    {
        int n = _model.Excluded.Count;
        Summary.Text = n == 0 ? "All folders are included" : n == 1 ? "1 folder left out" : $"{n} folders left out";
        NoneButton.IsEnabled = _model.RootsLoaded;
    }

    private void SelectAll_Click(object sender, RoutedEventArgs e) => _model.SelectAll();
    private void SelectNone_Click(object sender, RoutedEventArgs e) => _model.SelectNone();
    private void Ok_Click(object sender, RoutedEventArgs e) => DialogResult = true;
}

/// <summary>The folder tree and the set of excluded folders it edits.</summary>
public sealed class FolderTree
{
    private readonly string _root;
    private readonly Action _changed;

    public FolderTree(string root, HashSet<string> excluded, Action changed)
    {
        _root = root;
        Excluded = new HashSet<string>(excluded, StringComparer.OrdinalIgnoreCase);
        _changed = changed;
    }

    public HashSet<string> Excluded { get; }
    public bool SkipHidden { get; set; }

    public void SetSkipHidden(bool on) { SkipHidden = on; Refresh(); }
    public ObservableCollection<FolderNode> Roots { get; } = new();
    public bool RootsLoaded { get; private set; }

    public void LoadRoots()
    {
        Roots.Add(FolderNode.Placeholder("Loading…"));
        Task.Run(() => ListFolders(_root)).ContinueWith(t =>
        {
            Roots.Clear();
            if (t.Result is null) { Roots.Add(FolderNode.Placeholder("This folder can't be read right now.")); }
            else if (t.Result.Count == 0) { Roots.Add(FolderNode.Placeholder("(no subfolders)")); }
            else foreach (var (name, hidden) in t.Result) Roots.Add(new FolderNode(this, null, name, hidden));
            RootsLoaded = true;
            _changed();
        }, TaskScheduler.FromCurrentSynchronizationContext());
    }

    /// <summary>Subfolders of a folder (name, hidden), or null if it can't be read. SyncSamurai's own and system folders are left out.</summary>
    public static List<(string Name, bool Hidden)>? ListFolders(string path)
    {
        try
        {
            return new DirectoryInfo(path).EnumerateDirectories()
                .Where(d => !d.Name.Equals(PathFilter.DataFolderName, StringComparison.OrdinalIgnoreCase)
                            && !d.Name.Equals("$RECYCLE.BIN", StringComparison.OrdinalIgnoreCase)
                            && !d.Name.Equals("System Volume Information", StringComparison.OrdinalIgnoreCase))
                .OrderBy(d => d.Name, StringComparer.CurrentCultureIgnoreCase)
                .Select(d => (d.Name, d.Attributes.HasFlag(FileAttributes.Hidden))).ToList();
        }
        catch { return null; }
    }

    public string PathOf(string rel) => Path.Combine(_root, rel.Replace('/', Path.DirectorySeparatorChar));

    public void SelectAll() { Excluded.Clear(); Refresh(); }

    public void SelectNone()
    {
        Excluded.Clear();
        foreach (var r in Roots.Where(r => r.ShowCheck)) Excluded.Add(r.Rel);
        Refresh();
    }

    public void Exclude(string rel, bool exclude)
    {
        string prefix = rel + "/";
        Excluded.RemoveWhere(x => x.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));  // inside it: no longer needed
        if (exclude) Excluded.Add(rel); else Excluded.Remove(rel);
        Refresh();
    }

    public bool AnyBelow(string rel) =>
        Excluded.Any(x => x.StartsWith(rel + "/", StringComparison.OrdinalIgnoreCase));

    public bool IsOrIsInsideExcluded(string rel, bool includeSelf)
    {
        string[] parts = rel.Split('/');
        for (int i = includeSelf ? parts.Length : parts.Length - 1; i >= 1; i--)
            if (Excluded.Contains(string.Join('/', parts.Take(i)))) return true;
        return false;
    }

    private void Refresh()
    {
        void Walk(IEnumerable<FolderNode> nodes)
        {
            foreach (var n in nodes) { n.Refresh(); Walk(n.Children); }
        }
        Walk(Roots);
        _changed();
    }
}

public sealed class FolderNode : ObservableObject
{
    private readonly FolderTree? _tree;
    private bool _expanded;
    private bool _loaded;

    private readonly FolderNode? _parent;

    public FolderNode(FolderTree tree, FolderNode? parent, string name, bool hidden = false)
    {
        _tree = tree;
        _parent = parent;
        IsHidden = hidden;
        Name = name;
        Rel = parent is null ? name : parent.Rel + "/" + name;
        ShowCheck = true;
        Children.Add(Placeholder("Loading…"));   // so the expand arrow shows; replaced when opened
    }

    private FolderNode(string text) { Name = text; Rel = ""; ShowCheck = false; }

    public static FolderNode Placeholder(string text) => new(text);

    public string Name { get; }
    public string Rel { get; }
    public bool ShowCheck { get; }
    public bool IsHidden { get; }

    /// <summary>Skipped because it (or a folder around it) is hidden and hidden items are being left out.</summary>
    private bool HiddenSkipped => _tree is { SkipHidden: true } && (IsHidden || (_parent?.HiddenSkipped ?? false));
    public ObservableCollection<FolderNode> Children { get; } = new();

    public bool IsExpanded
    {
        get => _expanded;
        set
        {
            if (!Set(ref _expanded, value) || !value || _loaded || _tree is null) return;
            _loaded = true;
            var tree = _tree;
            Task.Run(() => FolderTree.ListFolders(tree.PathOf(Rel))).ContinueWith(t =>
            {
                Children.Clear();
                if (t.Result is null) Children.Add(Placeholder("This folder can't be read right now."));
                else if (t.Result.Count == 0) Children.Add(Placeholder("(no subfolders)"));
                else foreach (var (n, h) in t.Result) Children.Add(new FolderNode(tree, this, n, h));
            }, TaskScheduler.FromCurrentSynchronizationContext());
        }
    }

    /// <summary>Ticked, unticked, or null (some folders inside are left out).</summary>
    public bool? Check
    {
        get
        {
            if (_tree is null || HiddenSkipped) return false;
            if (_tree.IsOrIsInsideExcluded(Rel, includeSelf: true)) return false;
            return _tree.AnyBelow(Rel) ? null : true;
        }
        set { if (_tree is not null) _tree.Exclude(Rel, exclude: value == false); }
    }

    /// <summary>Folders inside a left-out folder can't be changed on their own.</summary>
    public bool Enabled => _tree is not null && !HiddenSkipped && !_tree.IsOrIsInsideExcluded(Rel, includeSelf: false);

    public double Fade => Check == false ? 0.6 : 1.0;

    public string Comment => HiddenSkipped ? "Hidden: left out"
        : _tree is not null && _tree.Excluded.Contains(Rel) ? "Exclude /" + Rel
        : Check == null ? "Multiple selections" : "";

    public void Refresh()
    {
        Raise(nameof(Check)); Raise(nameof(Enabled)); Raise(nameof(Fade)); Raise(nameof(Comment));
    }
}
