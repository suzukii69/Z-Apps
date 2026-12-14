using System.Windows;
using System.Windows.Media;
using SyncSamurai.App.Infrastructure;
using SyncSamurai.Core;
using SyncSamurai.Core.Models;
using SyncSamurai.Core.Planning;
using SyncSamurai.Core.State;

namespace SyncSamurai.App.ViewModels;

public enum JobState { Idle, Busy, Ok, Warning, Error }

/// <summary>What a running job is doing right now (None: not running).</summary>
public enum JobActivity { None, Analyzing, Syncing, Running }

/// <summary>A job in the left-hand list, plus its latest analysis and compare rows.</summary>
public sealed class JobItemViewModel : ObservableObject
{
    private JobDefinition _job;
    private string _statusText = "Not analyzed yet";
    private JobState _state = JobState.Idle;

    public JobItemViewModel(JobDefinition job)
    {
        _job = job;
    }

    /// <summary>The saved job: what Analyze, Sync and the scheduler use.</summary>
    public JobDefinition Job
    {
        get => _job;
        set
        {
            _job = value;
            RaiseShown();
        }
    }

    private JobDefinition? _pending;
    private readonly List<string> _pendingChanges = new();

    /// <summary>
    /// Changes made from the right-click menu or "Change folder" that haven't been applied yet. They are shown on screen
    /// but nothing uses them until "Apply Changes" saves them.
    /// </summary>
    public JobDefinition? Pending => _pending;

    /// <summary>What the screen shows: the unapplied changes if there are any, otherwise the saved job.</summary>
    public JobDefinition Shown => _pending ?? _job;

    public bool HasPendingChanges => _pending is not null;

    public IReadOnlyList<string> PendingChanges => _pendingChanges;

    public string PendingSummary => _pendingChanges.Count switch
    {
        0 => "",
        1 => _pendingChanges[0],
        _ => string.Join("\n", _pendingChanges.Select(c => "• " + c)),
    };

    public string PendingTitle => _pendingChanges.Count == 1
        ? "1 change to this job hasn't been applied yet"
        : $"{_pendingChanges.Count} changes to this job haven't been applied yet";

    /// <summary>Holds a draft. <paramref name="key"/> names the option, so changing it again replaces the earlier line.</summary>
    public void SetPending(JobDefinition draft, string what, string key)
    {
        _pending = draft;
        _pendingChanges.RemoveAll(c => c == key || c.StartsWith(key + ": ", StringComparison.Ordinal));
        _pendingChanges.Add(what);
        RaiseShown();
    }

    public void ClearPending()
    {
        _pending = null;
        _pendingChanges.Clear();
        RaiseShown();
    }

    private void RaiseShown()
    {
        foreach (var n in new[] { nameof(Job), nameof(Shown), nameof(Name), nameof(Subtitle), nameof(DirectionGlyph),
                     nameof(DirectionText), nameof(HasPendingChanges), nameof(PendingSummary), nameof(PendingTitle), nameof(PendingChanges),
                     nameof(GroupName), nameof(IsMulti), nameof(IsSingle), nameof(TargetsBadge), nameof(LeftPath), nameof(RightPath), nameof(AutoColumn), nameof(Tip) })
            Raise(n);
        System.Windows.Input.CommandManager.InvalidateRequerySuggested(); // Apply Changes / Discard turn on at once
    }

    public string Name => Shown.Name;

    private bool _tagged;

    /// <summary>Ticked in "select several jobs" mode (for deleting more than one job at once).</summary>
    public bool Tagged
    {
        get => _tagged;
        set { if (Set(ref _tagged, value)) TaggedChanged?.Invoke(); }
    }

    public static event Action? TaggedChanged;

    /// <summary>When the job was added; used to sort the job list.</summary>
    public DateTime Added => Job.CreatedUtc ?? DateTime.MinValue;

    private DateTime _lastUsed = DateTime.MinValue;

    /// <summary>When the job was last analyzed or synced (UTC); MinValue if never. Used to sort the job list.</summary>
    public DateTime LastUsed { get => _lastUsed; set => Set(ref _lastUsed, value); }

    /// <summary>Higher = needs more attention (error, warning, ...), for "problems first".</summary>
    public int Severity => (int)State;
    public string Subtitle => $"{Short(Shown.LeftPath)}  {DirectionGlyph}  {Short(Shown.RightPath)}";

    public string DirectionGlyph => Shown.Direction switch
    {
        SyncDirection.TwoWay => "⇄",
        SyncDirection.LeftToRight => "→",
        _ => "←",
    };

    public string DirectionText => Shown.Direction switch
    {
        SyncDirection.TwoWay => "Two-way sync",
        SyncDirection.LeftToRight => "Backup: Left → Right",
        _ => "Backup: Right → Left",
    };

    private string _autoText = "";

    /// <summary>"⏱ every 30 min · next 14:30", or empty for manual jobs.</summary>
    public string AutoText
    {
        get => _autoText;
        set { if (Set(ref _autoText, value)) Raise(nameof(HasAuto)); }
    }

    public bool HasAuto => _autoText.Length > 0;

    public string StatusText
    {
        get => _statusText;
        set { if (Set(ref _statusText, value)) Raise(nameof(Tip)); }
    }

    public JobState State
    {
        get => _state;
        set
        {
            if (Set(ref _state, value))
            {
                if (value != JobState.Busy) _activity = JobActivity.None;
                else _queued = false;
                Raise(nameof(StateBrush)); Raise(nameof(Severity)); RaiseLook(); ActivityChanged?.Invoke();
            }
        }
    }

    private JobActivity _activity;
    private bool _queued;

    /// <summary>Raised when any job starts, stops or queues (the group headings in the list show whether a group is busy).</summary>
    public static event Action? ActivityChanged;

    /// <summary>Analyzing, syncing or running automatically (set together with State = Busy).</summary>
    public JobActivity Activity
    {
        get => _activity;
        set { if (_activity != value) { _activity = value; RaiseLook(); ActivityChanged?.Invoke(); } }
    }

    /// <summary>Due to run automatically, waiting for another job to finish.</summary>
    public bool Queued
    {
        get => _queued;
        set { if (_queued != value) { _queued = value; RaiseLook(); ActivityChanged?.Invoke(); } }
    }

    public bool IsActive => State == JobState.Busy || _queued;

    public Brush StateBrush => (Brush)Application.Current.Resources[_state switch
    {
        JobState.Busy => "ToLeft",
        JobState.Ok => "ToRight",
        JobState.Warning => "ConflictBrush",
        JobState.Error => "DeleteBrush",
        _ => "NeutralBrush",
    }];

    // ---------------- how the job looks in the list and the All Jobs overview ----------------

    /// <summary>The user's group for the job, or else the kind of job it is.</summary>
    public bool IsMulti => Shown.IsMultiTarget;
    public bool IsSingle => !IsMulti;
    public string TargetsBadge => IsMulti ? "×" + (Shown.ExtraTargets.Count + 1) : "";

    public string GroupName => !string.IsNullOrWhiteSpace(Shown.Group) ? Shown.Group
        : IsMulti ? "Multi-Target Jobs"
        : Shown.Direction == SyncDirection.TwoWay ? "Sync Jobs" : "Backup Jobs";
    public string LeftPath => Shown.LeftPath;
    public string RightPath => Shown.RightPath;

    /// <summary>The latest saved status (null: never analyzed or synced).</summary>
    public JobStatus? Record { get; private set; }
    public DateTime RecordStamp { get; set; }

    private bool? _reachable;

    /// <summary>Automatic jobs only: whether both folders answered the last time we looked (null: not checked).</summary>
    public bool? Reachable
    {
        get => _reachable;
        set { if (_reachable != value) { _reachable = value; RaiseLook(); } }
    }

    public void SetRecord(JobStatus? record)
    {
        Record = record;
        if (record is not null && State != JobState.Busy)
        {
            var when = record.WhenUtc.ToLocalTime();
            StatusText = $"{Look.Text} {when:g}: {record.Summary}";
            State = record.Phase switch
            {
                JobPhase.Failed or JobPhase.NotConnected => JobState.Error,
                JobPhase.SafetyStop or JobPhase.Stopped or JobPhase.SyncedWithProblems => JobState.Warning,
                _ when record.Conflicts > 0 => JobState.Warning,
                JobPhase.Synced or JobPhase.InSync => JobState.Ok,
                _ => JobState.Idle,
            };
        }
        RaiseLook();
    }

    private void RaiseLook()
    {
        foreach (var n in new[] { nameof(BadgeText), nameof(BadgeBrush), nameof(BadgeTextBrush), nameof(IconGlyph), nameof(IconBrush), nameof(IsSpinning),
                     nameof(LastRunUtc), nameof(LastRunText), nameof(Tip) })
            Raise(n);
    }

    private const string CircleArrows = "\uE895", Tick = "\uE73E", Alert = "\uE783", Warn = "\uE7BA", Magnifier = "\uE721", Clock = "\uE823", StopSquare = "\uE71A";
    private static Brush Colour(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(System.Windows.Media.Color.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }

    private static readonly Brush Green = Colour(0x4C, 0xB8, 0x5C), PaleGreen = Colour(0xB5, 0xD9, 0x96), Purple = Colour(0xB7, 0x92, 0xD2),
        Red = Colour(0xE5, 0x68, 0x68), Amber = Colour(0xE8, 0xB1, 0x4C), Blue = Colour(0x5A, 0xA7, 0xEA), Grey = Colour(0x8B, 0x91, 0x9A);

    private (string Text, Brush? Badge, string Glyph, Brush Icon) Look
    {
        get
        {
            if (State == JobState.Busy)
                return _activity switch
                {
                    JobActivity.Analyzing => ("Analyzing", Blue, Magnifier, Blue),
                    JobActivity.Syncing => ("Syncing", Blue, CircleArrows, Blue),
                    _ => ("Running", Blue, CircleArrows, Blue),
                };
            if (_queued) return ("Waiting", Blue, Clock, Blue);
            if (Reachable == false) return ("Not connected", Purple, Alert, Red);
            var idle = ("(idle)", (Brush?)null, CircleArrows, Grey);
            if (Record is not { } r) return idle;
            return r.Phase switch
            {
                JobPhase.NotConnected => Reachable == true ? idle : ("Not connected", Purple, Alert, Red),
                JobPhase.Failed => ("Failed", Red, Alert, Red),
                JobPhase.SafetyStop => ("Safety stop", Amber, Warn, Amber),
                JobPhase.Stopped => ("Stopped", Amber, StopSquare, Red),
                JobPhase.SyncedWithProblems => ("Had problems", Amber, Warn, Amber),
                _ when r.Conflicts > 0 => ("Conflicts", Amber, Warn, Amber),
                JobPhase.Synced => ("Synced", Green, Tick, Green),
                JobPhase.InSync => ("In sync", Green, Tick, Green),
                JobPhase.Analyzed => ("Analyzed", PaleGreen, Tick, PaleGreen),
                _ => idle,
            };
        }
    }

    public string BadgeText => Look.Text;
    public Brush BadgeBrush => Look.Badge ?? Brushes.Transparent;
    public Brush BadgeTextBrush => Look.Badge is null ? Grey : Brushes.Black;
    public string IconGlyph => Look.Glyph;
    public Brush IconBrush => Look.Icon;
    /// <summary>At work: the chasing arrows are shown in place of the still picture.</summary>
    public bool IsSpinning => State == JobState.Busy;
    public DateTime LastRunUtc => Record?.WhenUtc ?? DateTime.MinValue;
    public string LastRunText => Record is null ? "" : Record.WhenUtc.ToLocalTime().ToString("g");

    /// <summary>The "Auto" column: what starts this job by itself, for example "Connect, Start +160s".</summary>
    public string AutoColumn
    {
        get
        {
            var a = Job.Automation;
            if (!a.Enabled || !a.HasAnyTrigger) return "";
            var parts = new List<string>();
            if (a.OnDriveConnect) parts.Add("Connect");
            if (a.OnAppStart) parts.Add(a.StartDelaySeconds > 0 ? $"Start +{a.StartDelaySeconds}s" : "Start");
            if (a.OnFileChange) parts.Add("Changes");
            if (a.Every > 0) parts.Add("Every " + a.EveryText());
            if (a.DailyTimes.Count > 0) parts.Add("Timed");
            if (a.OnLogoff) parts.Add("Sign-out");
            return string.Join(", ", parts);
        }
    }

    public string Tip => $"{Name}\n{(!IsMulti ? DirectionText : Shown.FillInOrder ? "Multi-target backup, filled in order" : "Multi-target backup, a copy on each")}\nLeft:  {LeftPath}\nRight: {string.Join("\n       ", Shown.ExtraTargets.Prepend(RightPath))}\n{StatusText}" + (HasAuto ? "\n" + AutoText : "");

    // ---------------- results ----------------

    /// <summary>When the rows were loaded from the saved results: the time of those results.</summary>
    public DateTime? ResultsUtc { get; set; }

    /// <summary>Shows the saved results of an earlier run (read only: Analyze again before changing anything).</summary>
    public void SetSavedRows(List<RowViewModel> rows, DateTime when)
    {
        Analysis = null;
        AnalysisIsFresh = false;
        Rows = rows;
        _index = rows.ToDictionary(r => r.RelPath, StringComparer.OrdinalIgnoreCase);
        ResultsUtc = when;
    }

    /// <summary>Latest Analyze result. Set to stale after a sync, since the plan has been used up.</summary>
    public AnalysisResult? Analysis { get; private set; }
    public bool AnalysisIsFresh { get; set; }

    public List<RowViewModel> Rows { get; private set; } = new();
    private Dictionary<string, RowViewModel> _index = new(StringComparer.OrdinalIgnoreCase);

    public void SetAnalysis(AnalysisResult analysis, List<RowViewModel> rows)
    {
        Analysis = analysis;
        AnalysisIsFresh = true;
        ResultsUtc = null;
        Rows = rows;
        _index = rows.ToDictionary(r => r.RelPath, StringComparer.OrdinalIgnoreCase);
        RefreshRows(null);
    }

    /// <summary>"Clear": takes the last result off the screen. Saved results from the same run are not brought back.</summary>
    public void ClearResults()
    {
        ClearedResultsUtc = Record?.ItemsUtc;
        SetSavedRows(new List<RowViewModel>(), default);
        ResultsUtc = null;
        State = JobState.Idle;
        StatusText = "";
    }

    public DateTime? ClearedResultsUtc { get; private set; }

    public RowViewModel? FindRow(string relPath) => _index.GetValueOrDefault(relPath);

    /// <summary>Re-reads the plan into the rows (all rows, or just the given paths).</summary>
    public void RefreshRows(IReadOnlyCollection<string>? onlyPaths)
    {
        if (Analysis is null) return;
        var plan = Analysis.Plan;
        var byPath = new Dictionary<string, SyncAction>(StringComparer.OrdinalIgnoreCase);
        var byFrom = new Dictionary<string, SyncAction>(StringComparer.OrdinalIgnoreCase);
        foreach (var a in plan.Actions)
        {
            byPath[a.RelPath] = a;
            if (a.FromRelPath is not null) byFrom[a.FromRelPath] = a;
        }
        var conflicts = plan.Conflicts.ToDictionary(c => c.RelPath, StringComparer.OrdinalIgnoreCase);
        var inSync = new HashSet<string>(plan.RecordInSync.Select(r => r.RelPath), StringComparer.OrdinalIgnoreCase);

        IEnumerable<RowViewModel> targets = onlyPaths is null
            ? Rows
            : onlyPaths.Select(FindRow).Where(r => r is not null).Select(r => r!);
        foreach (var row in targets)
            row.Apply(byPath.GetValueOrDefault(row.RelPath), byFrom.GetValueOrDefault(row.RelPath),
                conflicts.GetValueOrDefault(row.RelPath), inSync.Contains(row.RelPath));
    }

    private static string Short(string path)
    {
        if (path.Length <= 34) return path;
        return path[..12] + "…" + path[^20..];
    }
}
