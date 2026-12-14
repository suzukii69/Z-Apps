using System.Collections.ObjectModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using SyncSamurai.Protocol;

namespace SyncSamurai.AgentApp;

/// <summary>The Active Job panel's list: the run's files as a tree of jobs and folders that open and close.</summary>
public sealed partial class MainWindow
{
    private readonly List<FileRow> _rows = new();
    private ObservableCollection<FileRow> _lines = new();
    private readonly Dictionary<string, FileRow> _headers = new();
    private readonly HashSet<string> _closed = new();
    private (string Column, bool Down) _sort;
    private bool _stale;
    private long _laidOutAt;

    private void StartFileList()
    {
        Files.ItemsSource = _lines;
        Files.Sorting += (_, e) =>
        {
            // The list's own sorting would pull the tree apart: sort the files inside their folders instead.
            e.Handled = true;
            string column = e.Column.Header as string ?? "";
            _sort = (column, _sort.Column == column && !_sort.Down);
            LayOut();
        };
        // The list marks a click on a cell as dealt with, so ask for those too.
        Files.AddHandler(InputElement.PointerReleasedEvent, (_, e) =>
        {
            if (e.InitialPressMouseButton != MouseButton.Left) return;
            var row = (e.Source as Visual)?.FindAncestorOfType<DataGridRow>(includeSelf: true);
            if (row?.DataContext is FileRow { IsHeader: true } header) Open(header.Key, _closed.Contains(header.Key));
        }, handledEventsToo: true);
        Files.AddHandler(InputElement.KeyDownEvent, (_, e) =>
        {
            if (Files.SelectedItem is not FileRow { IsHeader: true } header) return;
            if (e.Key == Key.Left) Open(header.Key, false);
            else if (e.Key == Key.Right) Open(header.Key, true);
            else if (e.Key is Key.Space or Key.Enter) Open(header.Key, _closed.Contains(header.Key));
            else return;
            e.Handled = true;
        }, RoutingStrategies.Tunnel);
    }

    private void Open(string key, bool open)
    {
        if (open ? !_closed.Remove(key) : !_closed.Add(key)) return;
        LayOut();
        if (_headers.TryGetValue(key, out var header)) Files.SelectedItem = header;
    }

    private bool Shown(FileRow r)
    {
        if (_selected.Length > 0 && r.Job != _selected) return false;
        if (FilterWaiting.IsChecked == true && r.State is not ("waiting" or "copying")) return false;
        if (FilterDone.IsChecked == true && r.State != "done") return false;
        if (FilterFailed.IsChecked == true && r.State != "failed") return false;
        return string.IsNullOrWhiteSpace(SearchBox.Text) || r.Name.Contains(SearchBox.Text, StringComparison.OrdinalIgnoreCase)
            || r.Folder.Contains(SearchBox.Text, StringComparison.OrdinalIgnoreCase);
    }

    private Comparison<FileRow>? Order()
    {
        Comparison<FileRow>? by = _sort.Column switch
        {
            "Item" => (a, b) => StringComparer.CurrentCultureIgnoreCase.Compare(a.Name, b.Name),
            "Action" => (a, b) => string.CompareOrdinal(a.ActionText, b.ActionText),
            "Status" => (a, b) => string.CompareOrdinal(a.Status, b.Status),
            "L Size" or "R Size" => (a, b) => a.Size.CompareTo(b.Size),
            "L Date" or "R Date" => (a, b) => string.CompareOrdinal(a.Modified, b.Modified),
            _ => null,
        };
        return by is not null && _sort.Down ? (a, b) => by(b, a) : by;
    }

    /// <summary>Works the tree out again and changes only the lines that differ, so the list keeps its place.</summary>
    private void LayOut()
    {
        _stale = false;
        _laidOutAt = Environment.TickCount64;
        bool atTop = _activeJob.KeepInView && _run?.State == BackupProgress.Running;
        var tree = FileTree.Build(_rows.Where(Shown).ToList(), f => f.Job, f => f.Folder, f => f.Name,
            f => f.State == "copying" ? 0 : f.State == "waiting" ? 1 : 2, Order(), _closed, atTop ? _current : null);
        var wanted = new List<FileRow>(tree.Count);
        foreach (var line in tree)
        {
            var row = line.File;
            if (row is null)
            {
                if (!_headers.TryGetValue(line.Key, out row)) _headers[line.Key] = row = new FileRow(line.Key);
                row.Sum(line);
            }
            row.Place(line.Depth);
            wanted.Add(row);
        }
        Show(wanted);
        EmptyText.IsVisible = _lines.Count == 0;
        Count();
    }

    /// <summary>The filter buttons say how many files each would show.</summary>
    private void Count()
    {
        int all = 0, changes = 0, done = 0, failed = 0;
        foreach (var r in _rows)
        {
            if (_selected.Length > 0 && r.Job != _selected) continue;
            all++;
            if (r.State is "waiting" or "copying") changes++;
            else if (r.State == "done") done++;
            else if (r.State == "failed") failed++;
        }
        static string Some(string what, int n) => n > 0 ? $"{what} ({n:N0})" : what;
        FilterAll.Content = Some("☰  All", all);
        FilterWaiting.Content = Some("⇆  Changes", changes);
        FilterDone.Content = Some("✔  Done", done);
        FilterFailed.Content = Some("⚠  Errors", failed);
    }

    private void Show(List<FileRow> wanted)
    {
        var present = _lines.ToHashSet();
        var keep = wanted.ToHashSet();
        // Changing very many lines one by one is slower than handing the list a new set.
        if (wanted.Count(w => !present.Contains(w)) + present.Count(p => !keep.Contains(p)) > 500)
        {
            Files.ItemsSource = _lines = new ObservableCollection<FileRow>(wanted);
            return;
        }
        for (int i = _lines.Count - 1; i >= 0; i--)
            if (!keep.Contains(_lines[i])) { present.Remove(_lines[i]); _lines.RemoveAt(i); }
        for (int i = 0; i < wanted.Count; i++)
        {
            // A line that has moved further down (a finished file) is taken out here and put back when its turn comes.
            while (i + 1 < _lines.Count && _lines[i] != wanted[i] && _lines[i + 1] == wanted[i]) { present.Remove(_lines[i]); _lines.RemoveAt(i); }
            if (i < _lines.Count && _lines[i] == wanted[i]) continue;
            if (present.Contains(wanted[i])) _lines.Remove(wanted[i]);
            _lines.Insert(i, wanted[i]);
            present.Add(wanted[i]);
        }
    }

    /// <summary>Keeps the job and file being copied at the top of the list, unless the user turned that off. A very long
    /// run is laid out less often, to stay quick.</summary>
    private void Follow()
    {
        if (_stale && Environment.TickCount64 - _laidOutAt >= (_rows.Count > 5000 ? 3000 : 0)) LayOut();
        if (!_activeJob.KeepInView || _current is not { IsCopying: true } file || !Shown(file) || _lines.Count == 0) return;
        // Inside a closed folder, the nearest one that can be seen stands for the file.
        var target = file;
        for (string path = file.Folder; !_lines.Contains(target) && path.Length > 0; path = path[..Math.Max(0, path.LastIndexOf('/'))])
            if (_headers.TryGetValue(file.Job + "\n" + path, out var folder)) target = folder;
        if (!_lines.Contains(target)) target = _lines[0];
        Files.ScrollIntoView(_lines[0], null);
        Files.ScrollIntoView(target, null);
    }

    private void Filter_Changed(object? sender, RoutedEventArgs e)
    {
        if (_activeJob is not null) LayOut();
    }
}
