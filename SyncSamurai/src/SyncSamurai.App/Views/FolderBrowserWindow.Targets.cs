using System.IO;
using System.Windows;
using SyncSamurai.App.Infrastructure;
using SyncSamurai.Core;

namespace SyncSamurai.App.Views;

/// <summary>Several targets at once: the right-hand panel lists drives or folders to tick ("Add targets", and choosing the
/// first target of a backup).</summary>
public partial class FolderBrowserWindow
{
    private TargetPicks? _picks;   // null when only one folder can be chosen
    private bool _firstTarget;      // choosing a backup's first target: folders are still ticked as usual
    private readonly List<PickItem> _listed = new();
    private int _listing;

    /// <summary>The targets to add (those ticked, or else the folder chosen on the left), or null if cancelled.</summary>
    public static IReadOnlyList<string>? ChooseTargets(Window? owner, string source, IReadOnlyList<string> existing)
    {
        var w = new FolderBrowserWindow("Add targets: drives or folders", "", new HashSet<string>(), true)
        {
            Owner = owner is { IsVisible: true } ? owner : null,
        };
        w.PickTargets(new TargetPicks(source, existing));
        if (w.ShowDialog() != true) return null;
        return w._picks!.Chosen.Count > 0 ? w._picks.Chosen.ToList() : new[] { JobRules.CleanPath(w.CurrentPath) };
    }

    private void AllowSeveralTargets(TargetPicks picks)
    {
        (_picks, _firstTarget) = (picks, true);
        Hint.Text = "Select This Computer on the left to tick one or more drives as targets. Or select a single drive or folder " +
                    "(or type a path) and, on the right, untick anything the job should leave out.";
    }

    /// <summary>True while the right-hand panel should offer targets to tick rather than the chosen folder's subfolders.</summary>
    private bool ListsTargets => _picks is not null &&
        (!_firstTarget || (CurrentPath.Length == 0 && Tree.SelectedItem is BrowseNode { Path.Length: 0 }));

    /// <summary>The targets ticked, when choosing a backup's first target and OK was pressed on that list.</summary>
    private IReadOnlyList<string>? SeveralChosen =>
        _firstTarget && PickList.Visibility == Visibility.Visible && _picks!.Chosen.Count > 0 ? _picks.Chosen.ToList() : null;

    private void ShowPickMode(bool targets)
    {
        if (_picks is null) return;
        PickList.Visibility = targets ? Visibility.Visible : Visibility.Collapsed;
        TickTree.Visibility = targets ? Visibility.Collapsed : Visibility.Visible;
        RightTitle.Text = !targets ? "Folders to include" : _firstTarget ? "Targets (tick one or more)" : "Targets to add";
    }

    private void PickTargets(TargetPicks picks)
    {
        _picks = picks;
        Title = "Add targets";
        Hint.Text = "Tick drives on the right to add several targets at once. For folders instead, select a drive or folder " +
                    "on the left (or type a path) and tick the folders inside it. With nothing ticked, OK adds the one selected on the left.";
        HiddenBox.Visibility = Visibility.Collapsed;
        ShowPickMode(true);
        ShowDrives();
    }

    private void ShowDrives() => Fill(_computer.Children.Select(n => (n.Name, n.Path, n.Comment)));

    /// <summary>Lists what is inside the chosen path (the drives, when there is none).</summary>
    private async void ShowPickable()
    {
        string path = CurrentPath;
        if (path.Length == 0) { if (Tree.SelectedItem is BrowseNode node && node != _computer) Fill(node.Children.Select(n => (n.Name, n.Path, n.Comment))); else ShowDrives(); return; }
        int mine = ++_listing;
        string real = VolumePath.TryResolve(path) ?? path;
        var folders = await Task.Run(() => FolderTree.ListFolders(real));
        if (mine != _listing) return;   // the path has changed meanwhile
        Fill((folders ?? new()).Where(f => !f.Hidden).Select(f => (f.Name, Path.Combine(path, f.Name), "")));
        if (folders is null) Summary.Text = "This folder can't be read right now.\n" + Summary.Text;
    }

    private void Fill(IEnumerable<(string Name, string Path, string Comment)> items)
    {
        _listing++;
        _listed.Clear();
        _listed.AddRange(items.Select(i => new PickItem(i.Name, i.Path, i.Comment, this)));
        PickList.ItemsSource = _listed.ToList();
        RefreshPicks();
    }

    private void Picked(string path, bool on)
    {
        if (on) _picks!.Tick(path); else _picks!.Untick(path);
        RefreshPicks();
    }

    private void RefreshPicks()
    {
        var picks = _picks!;
        foreach (var item in _listed) item.Refresh();
        Summary.Text = picks.Chosen.Count == 0
            ? CurrentPath.Length > 0 ? $"Nothing ticked: OK adds {CurrentPath}" : "Nothing ticked yet."
            : (_firstTarget ? "Targets:  " : "Will add:  ")
              + string.Join("   →   ", picks.Chosen.Select((p, i) => $"Target {(_firstTarget ? i + 1 : picks.NumberOf(i))}: {p}"));
        AllButton.IsEnabled = _listed.Count > 0;
        NoneButton.IsEnabled = picks.Chosen.Count > 0;
        OkButton.IsEnabled = picks.Chosen.Count > 0 || CurrentPath.Length > 0;
    }

    private void PickAll()
    {
        foreach (var item in _listed) _picks!.Tick(item.Path);
        RefreshPicks();
    }

    private void PickNone()
    {
        _picks!.Clear();
        RefreshPicks();
    }

    /// <summary>One drive or folder that can be ticked as a target.</summary>
    public sealed class PickItem : ObservableObject
    {
        private readonly FolderBrowserWindow _window;
        private readonly string _comment;

        public PickItem(string name, string path, string comment, FolderBrowserWindow window)
        {
            Name = name; Path = path; _comment = comment; _window = window;
        }

        public string Name { get; }
        public string Path { get; }
        public bool Check { get => _window._picks!.Contains(Path); set => _window.Picked(Path, value); }
        public bool Enabled => _window._picks!.WhyNot(Path) is null;
        public string Comment => _window._picks!.WhyNot(Path) ?? _comment;
        public double Fade => Enabled ? 1 : 0.5;

        public void Refresh() { Raise(nameof(Check)); Raise(nameof(Enabled)); Raise(nameof(Comment)); Raise(nameof(Fade)); }
    }
}
