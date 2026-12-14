using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Windows;
using SyncSamurai.App.Infrastructure;
using SyncSamurai.Core;
using SyncSamurai.Protocol;
using SyncSamurai.Receiver;

namespace SyncSamurai.App.ViewModels;

/// <summary>A line of a remote backup's file list: a job or folder, or a file. The device is the left side, this PC the right.</summary>
public sealed class RemoteRow : ObservableObject
{
    private FileProgress? _file;
    private bool _running;

    /// <summary>A job or folder line.</summary>
    public RemoteRow(string key) => Key = key;

    public RemoteRow(FileProgress file)
    {
        int slash = file.Path.LastIndexOf('/');
        Name = file.Path[(slash + 1)..];
        Folder = slash < 0 ? "" : file.Path[..slash];
        Job = file.Job;
    }

    public string Key { get; } = "";
    public bool IsHeader => Key.Length > 0;
    public string Job { get; } = "";
    public string Name { get; private set; } = "";
    public string Folder { get; } = "";
    public long Size { get; private set; }
    public string State { get; private set; } = "";
    public int Percent { get; private set; }

    public Thickness Indent { get; private set; }
    public string Chevron { get; private set; } = "";
    public string Icon => !IsHeader ? "\uE7C3" : Key.Contains('\n') ? "\uE8B7" : "\uE895";
    /// <summary>A file being copied, or a job or folder with one under it.</summary>
    public bool Spinning { get; private set; }
    /// <summary>The job's own picture turns too.</summary>
    public bool SpinsName => Spinning && IsHeader && !Key.Contains('\n');
    public FontWeight Weight => IsHeader ? FontWeights.SemiBold : FontWeights.Normal;
    public string Tip => IsHeader ? Key.Replace('\n', '/') : Folder.Length > 0 ? $"{Job}/{Folder}/{Name}" : $"{Job}/{Name}";

    public string LSize { get; private set; } = "";
    public string LDate { get; private set; } = "";
    public string RSize { get; private set; } = "";
    public string RDate { get; private set; } = "";
    public string Symbol { get; private set; } = "";
    public string ActionText { get; private set; } = "";
    /// <summary>The name of the theme colour for the action and for the status.</summary>
    public string ActionColor { get; private set; } = "NeutralBrush";
    public string StatusColor { get; private set; } = "TextSecondary";
    public string Status { get; private set; } = "";
    public bool IsCopying { get; private set; }
    public double CopyPercent { get; private set; }

    private long Arrived => State == "done" ? Size : State == "copying" ? Size * Percent / 100 : 0;

    private static string Date(long ms) => ms > 0 ? Api.FromUnixMs(ms).ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss") : "";

    public void Apply(FileProgress f, bool running)
    {
        if (ReferenceEquals(_file, f) && _running == running) return;
        (_file, _running) = (f, running);
        (Size, State, Percent) = (f.Size, f.State, f.Percent);
        bool done = State == "done", removing = f.Action.StartsWith("delete"), towardDevice = f.Action is "get" or "delete";
        IsCopying = State == "copying" && running;
        CopyPercent = Percent;
        Spinning = IsCopying;
        (Symbol, ActionText, ActionColor) = f.Action switch
        {
            "get" => ("←", "Copy to the device", "ToLeft"),
            "conflict" => ("⚠", "Keep both", "ConflictBrush"),
            "delete" => ("L ✕", "Delete on the device", "DeleteBrush"),
            "delete-pc" => ("✕ R", "Delete on the PC", "DeleteBrush"),
            "copy" => ("→", "Copy to another target", "MoveBrush"),
            _ => ("→", "Copy → PC", "ToRight"),
        };
        (Status, StatusColor) = State switch
        {
            "done" => ("✓ Done", "ToRight"),
            "failed" => ("Error: " + (f.Message.Length > 0 ? f.Message : "not copied"), "DeleteBrush"),
            "copying" => running ? (Percent > 0 ? $"Copying {Percent}%" : "Copying…", "TextPrimary") : ("Interrupted", "ConflictBrush"),
            _ => (running ? "Waiting" : "Not copied", "TextSecondary"),
        };
        // The side the file comes from keeps its size and date; the other fills in as it arrives.
        string size = Fmt.Bytes(f.Size), date = Date(f.MtimeMs), there = done ? size : State == "copying" ? Fmt.Bytes(Arrived) : "",
            when = done ? date : "";
        (LSize, LDate, RSize, RDate) = removing
            ? done ? ("", "", "", "") : towardDevice ? (size, date, "", "") : ("", "", size, date)
            : towardDevice ? (there, when, size, date) : (size, date, there, when);
        Raise("");
    }

    /// <summary>What a job or folder line says about everything under it.</summary>
    public void Sum(FileTree.Line<RemoteRow> line)
    {
        int count = line.Files.Count, done = 0, failed = 0;
        long size = 0, arrived = 0;
        bool copying = false;
        foreach (var f in line.Files)
        {
            size += f.Size;
            arrived += f.Arrived;
            if (f.State == "done") done++;
            else if (f.State == "failed") failed++;
            copying |= f.IsCopying;
        }
        Name = line.Name;
        Size = size;
        Spinning = copying;
        Chevron = line.Open ? "\uE70D" : "\uE76C";
        LSize = Fmt.Bytes(size);
        RSize = arrived > 0 ? Fmt.Bytes(arrived) : "";
        (Symbol, ActionColor) = failed > 0 ? ("!", "DeleteBrush") : done == count ? ("=", "ToRight") : ("○", copying ? "ToRight" : "NeutralBrush");
        ActionText = "";
        (Status, StatusColor) = ($"{(copying ? "Copying · " : "")}{done:N0} of {count:N0} done" + (failed > 0 ? $" · {failed:N0} failed" : ""),
            failed > 0 ? "DeleteBrush" : done == count ? "ToRight" : "TextSecondary");
        Raise("");
    }

    public void Place(int depth)
    {
        var indent = new Thickness(depth * 18, 0, 0, 0);
        if (indent == Indent) return;
        Indent = indent;
        Raise(nameof(Indent));
    }
}

public enum RemoteFilter { All, Changes, Done, Failed }

/// <summary>
/// The files of one device's running (or last) backup, laid out as the Active Job panel: a tree of jobs and folders, the
/// file being copied kept in view, filters, search and a log. Read from what the receiver wrote, once a second.
/// </summary>
public sealed class RemoteRun(AppPaths paths, string deviceId) : ObservableObject
{
    private readonly DeviceFiles.Reader _reader = new(paths, deviceId);
    private readonly Dictionary<int, RemoteRow> _rows = new();
    private readonly Dictionary<string, RemoteRow> _headers = new();
    private readonly HashSet<string> _closed = new();
    private string _runId = "", _job = "", _search = "";
    private RemoteFilter _filter;
    private bool _keepInView = true, _running, _stale;
    private long _laidOutAt;
    private RemoteRow? _current;

    /// <summary>The two sides, as at the top of a job in the main window: the device on the left, this PC on the right.</summary>
    public sealed record Sides(string LeftTitle, string LeftPath, string Glyph, string Direction, string RightTitle, string RightPath);

    private Sides _ends = new("", "", "→", "", "", "");
    public Sides Ends { get => _ends; set => Set(ref _ends, value); }

    public ObservableCollection<RemoteRow> Lines { get; private set; } = new();
    public ObservableCollection<string> Log { get; } = new();
    /// <summary>The line to scroll to, after the list changed.</summary>
    public event Action<RemoteRow, RemoteRow>? Follow;

    /// <summary>Show only this job ("" = all of the device's).</summary>
    public string Job { get => _job; set { if (Set(ref _job, value)) LayOut(); } }
    public RemoteFilter Filter { get => _filter; set { if (Set(ref _filter, value)) LayOut(); } }
    public string Search { get => _search; set { if (Set(ref _search, value)) LayOut(); } }
    public bool KeepInView { get => _keepInView; set { if (Set(ref _keepInView, value)) LayOut(); } }

    public int CountAll { get; private set; }
    public int CountChanges { get; private set; }
    public int CountDone { get; private set; }
    public int CountFailed { get; private set; }
    public bool HasFiles => _rows.Count > 0;
    public string EmptyText { get; private set; } = "";

    /// <summary>Takes in what the device reported since last time.</summary>
    /// <param name="noFiles">What to say when there is no list to show.</param>
    public void Update(bool running, string noFiles)
    {
        bool changed = _reader.Read(), turned = running != _running;
        _running = running;
        if (_reader.RunId != _runId)
        {
            _runId = _reader.RunId;
            _rows.Clear();
            _headers.Clear();
            _current = null;
            Log.Clear();
            changed = true;
        }
        if (changed || turned)
        {
            var news = new List<FileProgress>();
            foreach (var (id, f) in _reader.Files)
            {
                if (!_rows.TryGetValue(id, out var row)) _rows[id] = row = new RemoteRow(f);
                bool ended = f.State is "done" or "failed" && row.State != f.State;
                row.Apply(f, running);
                if (f.State == "copying") _current = row;
                if (ended) news.Add(f);
            }
            foreach (var f in news.OrderBy(f => f.AtMs).TakeLast(500))
                Log.Add($"{Api.FromUnixMs(f.AtMs).ToLocalTime():HH:mm:ss}  {(f.State == "failed" ? "FAILED " + f.Message + " " : f.Action.StartsWith("delete") ? "Deleted" : "Copied ")}  {f.Job}/{f.Path}");
            while (Log.Count > 500) Log.RemoveAt(0);
            _stale = true;
        }
        string empty = _rows.Count == 0 ? noFiles : "";
        if (empty != EmptyText) { EmptyText = empty; Raise(nameof(EmptyText)); }
        // A very long run is laid out less often, to stay quick.
        if (_stale && Environment.TickCount64 - _laidOutAt >= (_rows.Count > 5000 ? 3000 : 0)) LayOut();
    }

    public void Toggle(RemoteRow header)
    {
        if (!header.IsHeader) return;
        if (!_closed.Remove(header.Key)) _closed.Add(header.Key);
        LayOut();
    }

    private bool Shown(RemoteRow r) =>
        (Job.Length == 0 || r.Job == Job || r.Job.StartsWith(Job + " → ", StringComparison.Ordinal))
        && Filter switch
        {
            RemoteFilter.Changes => r.State is "waiting" or "copying",
            RemoteFilter.Done => r.State == "done",
            RemoteFilter.Failed => r.State == "failed",
            _ => true,
        }
        && (Search.Length == 0 || r.Name.Contains(Search, StringComparison.OrdinalIgnoreCase) || r.Folder.Contains(Search, StringComparison.OrdinalIgnoreCase));

    private void LayOut()
    {
        _stale = false;
        _laidOutAt = Environment.TickCount64;
        var files = _rows.OrderBy(r => r.Key).Select(r => r.Value).ToList();
        var mine = files.Where(r => Job.Length == 0 || r.Job == Job || r.Job.StartsWith(Job + " → ", StringComparison.Ordinal)).ToList();
        (CountAll, CountChanges, CountDone, CountFailed) = (mine.Count, mine.Count(r => r.State is "waiting" or "copying"),
            mine.Count(r => r.State == "done"), mine.Count(r => r.State == "failed"));

        var current = KeepInView && _running && _current is { State: "copying" } c && Shown(c) ? c : null;
        var tree = FileTree.Build(files.Where(Shown).ToList(), f => f.Job, f => f.Folder, f => f.Name,
            f => f.State == "copying" ? 0 : f.State == "waiting" ? 1 : 2, null, _closed, current);
        var wanted = new List<RemoteRow>(tree.Count);
        foreach (var line in tree)
        {
            var row = line.File;
            if (row is null)
            {
                if (!_headers.TryGetValue(line.Key, out row)) _headers[line.Key] = row = new RemoteRow(line.Key);
                row.Sum(line);
            }
            row.Place(line.Depth);
            wanted.Add(row);
        }
        Show(wanted);
        Raise(nameof(CountAll)); Raise(nameof(CountChanges)); Raise(nameof(CountDone)); Raise(nameof(CountFailed)); Raise(nameof(HasFiles));

        if (current is null || Lines.Count == 0) return;
        var target = current;
        for (string path = current.Folder; !Lines.Contains(target) && path.Length > 0; path = path[..Math.Max(0, path.LastIndexOf('/'))])
            if (_headers.TryGetValue(current.Job + "\n" + path, out var folder)) target = folder;
        Follow?.Invoke(Lines[0], Lines.Contains(target) ? target : Lines[0]);
    }

    /// <summary>Changes only the lines that differ, so the list keeps its place.</summary>
    private void Show(List<RemoteRow> wanted)
    {
        var present = Lines.ToHashSet();
        var keep = wanted.ToHashSet();
        if (wanted.Count(w => !present.Contains(w)) + present.Count(p => !keep.Contains(p)) > 500)
        {
            Lines = new ObservableCollection<RemoteRow>(wanted);   // quicker than very many single changes
            Raise(nameof(Lines));
            return;
        }
        for (int i = Lines.Count - 1; i >= 0; i--)
            if (!keep.Contains(Lines[i])) { present.Remove(Lines[i]); Lines.RemoveAt(i); }
        for (int i = 0; i < wanted.Count; i++)
        {
            while (i + 1 < Lines.Count && Lines[i] != wanted[i] && Lines[i + 1] == wanted[i]) { present.Remove(Lines[i]); Lines.RemoveAt(i); }
            if (i < Lines.Count && Lines[i] == wanted[i]) continue;
            if (present.Contains(wanted[i])) Lines.Remove(wanted[i]);
            Lines.Insert(i, wanted[i]);
            present.Add(wanted[i]);
        }
    }
}

public sealed partial class MonitorDevice
{
    /// <summary>The files of its running or last backup.</summary>
    public RemoteRun? Run { get; set; }
    /// <summary>Set by the view: show the files in this device's card (in an overview, while it backs up).</summary>
    public bool ShowsFiles { get; private set; }

    public void ShowFiles(bool show)
    {
        if (show == ShowsFiles) return;
        ShowsFiles = show;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ShowsFiles)));
    }
}
