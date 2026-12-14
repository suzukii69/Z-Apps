using System.Windows;
using System.Windows.Media;
using SyncSamurai.App.Infrastructure;
using SyncSamurai.Core;
using SyncSamurai.Core.Execution;
using SyncSamurai.Core.Models;
using SyncSamurai.Core.Planning;
using SyncSamurai.Core.State;

namespace SyncSamurai.App.ViewModels;

public enum RowKind { Same, ToRight, ToLeft, MoveOnRight, MoveOnLeft, MovedAway, DeleteRight, DeleteLeft, Conflict, Untouched }

public enum RowFilter { All, Changes, ToRight, ToLeft, Deletes, Conflicts, Problems, Done, Equal }

/// <summary>One line in the compare grid: a path with both sides and what will happen to it.</summary>
public sealed class RowViewModel : ObservableObject
{
    private string _status = "";
    private ActionOutcome? _outcome;

    public RowViewModel(string relPath, FileEntry? left, FileEntry? right)
    {
        RelPath = relPath;
        Left = left;
        Right = right;
        int cut = relPath.LastIndexOf('\\');
        Name = cut < 0 ? relPath : relPath[(cut + 1)..];
        Folder = cut < 0 ? "" : relPath[..cut];
        IsDir = (left ?? right)?.IsDir ?? false;
    }

    public string RelPath { get; }
    public string Name { get; }
    public string Folder { get; }
    public bool IsDir { get; }
    public FileEntry? Left { get; }
    public FileEntry? Right { get; }

    public RowKind Kind { get; private set; }
    public string Reason { get; private set; } = "";

    public string Icon => IsDir ? "" : "";
    public string LSize => Left is { IsDir: false } l ? Fmt.Bytes(l.Size) : Left is null ? "" : "folder";
    public string RSize => Right is { IsDir: false } r ? Fmt.Bytes(r.Size) : Right is null ? "" : "folder";
    public string LDate => Left is null ? "—" : Left.MtimeUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss");
    public string RDate => Right is null ? "—" : Right.MtimeUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss");
    // The folder-tree view: how far in this row sits, and whether its folder is open.
    public int Depth { get; set; }
    public bool HasChildren { get; set; }
    public bool IsExpanded { get; set; } = true;
    public Thickness Indent => new(Depth * 18, 0, 0, 0);
    public string Chevron => !HasChildren ? "" : IsExpanded ? "\uE70D" : "\uE76C";

    public long SortSize => Math.Max(Left?.Size ?? 0, Right?.Size ?? 0);

    public string Symbol => Kind switch
    {
        RowKind.ToRight => "→",
        RowKind.ToLeft => "←",
        RowKind.MoveOnRight => "↪",
        RowKind.MoveOnLeft => "↩",
        RowKind.MovedAway => "↷",
        RowKind.DeleteRight => "✕ R",
        RowKind.DeleteLeft => "L ✕",
        RowKind.Conflict => "⚠",
        RowKind.Same => "=",
        _ => "·",
    };

    public string ActionText => Kind switch
    {
        RowKind.ToRight => IsDir ? "New folder → Right" : Right is null ? "Copy new → Right" : "Copy over → Right",
        RowKind.ToLeft => IsDir ? "New folder → Left" : Left is null ? "Copy new → Left" : "Copy over → Left",
        RowKind.MoveOnRight => "Rename on Right",
        RowKind.MoveOnLeft => "Rename on Left",
        RowKind.MovedAway => "Old name (renamed)",
        RowKind.DeleteRight => "Delete on Right",
        RowKind.DeleteLeft => "Delete on Left",
        RowKind.Conflict => "Conflict: choose a side",
        RowKind.Same => "In sync",
        _ => "No action",
    };

    public Brush ActionBrush => Res(Kind switch
    {
        RowKind.ToRight => "ToRight",
        RowKind.ToLeft => "ToLeft",
        RowKind.MoveOnRight or RowKind.MoveOnLeft or RowKind.MovedAway => "MoveBrush",
        RowKind.DeleteRight or RowKind.DeleteLeft => "DeleteBrush",
        RowKind.Conflict => "ConflictBrush",
        _ => "NeutralBrush",
    });

    public bool IsChange => Kind is not (RowKind.Same or RowKind.Untouched);

    public string Status
    {
        get => _status;
        private set => Set(ref _status, value);
    }

    public Brush StatusBrush => Res(_outcome switch
    {
        ActionOutcome.Done => "ToRight",
        ActionOutcome.Skipped => "ConflictBrush",
        ActionOutcome.Failed => "DeleteBrush",
        _ => "TextSecondary",
    });

    public bool HasProblem => _outcome is ActionOutcome.Skipped or ActionOutcome.Failed;

    public bool Matches(RowFilter f) => f switch
    {
        RowFilter.All => true,
        RowFilter.Changes => IsChange,
        RowFilter.ToRight => Kind is RowKind.ToRight or RowKind.MoveOnRight,
        RowFilter.ToLeft => Kind is RowKind.ToLeft or RowKind.MoveOnLeft,
        RowFilter.Deletes => Kind is RowKind.DeleteLeft or RowKind.DeleteRight,
        RowFilter.Conflicts => Kind == RowKind.Conflict,
        RowFilter.Problems => HasProblem,
        RowFilter.Done => _outcome == ActionOutcome.Done,
        RowFilter.Equal => Kind == RowKind.Same,
        _ => true,
    };

    /// <summary>Sets what the plan says for this path. Called after Analyze and after the user overrides a row.</summary>
    public void Apply(SyncAction? action, SyncAction? movedAwayBy, Conflict? conflict, bool recordedInSync)
    {
        (Kind, Reason) = (action, movedAwayBy, conflict) switch
        {
            ({ } a, _, _) => (KindOf(a), a.Kind == ActionKind.Move ? $"renamed from '{a.FromRelPath}'" : a.Reason),
            (null, { } m, _) => (RowKind.MovedAway, $"renamed to '{m.RelPath}'"),
            (null, null, { } c) => (RowKind.Conflict, c.Reason),
            _ when recordedInSync || (Left is not null && Right is not null) => (RowKind.Same, ""),
            _ => (RowKind.Untouched, Left is null ? "only on Right" : "only on Left"),
        };
        _outcome = null;
        Status = Kind == RowKind.Same ? "= Equal" : Kind == RowKind.Untouched ? "" : "Not synced yet";
        Raise(nameof(Kind)); Raise(nameof(Reason)); Raise(nameof(Symbol)); Raise(nameof(ActionText));
        Raise(nameof(ActionBrush)); Raise(nameof(StatusBrush)); Raise(nameof(IsChange));
    }

    private bool _copying;
    private double _copyPercent;

    /// <summary>True while this file's bytes are being copied; the Status column then shows the percentage.</summary>
    public bool IsCopying { get => _copying; private set => Set(ref _copying, value); }
    public double CopyPercent { get => _copyPercent; private set => Set(ref _copyPercent, value); }

    public void SetCopying(double percent)
    {
        CopyPercent = percent;
        IsCopying = true;
        Status = $"Copying {Math.Floor(percent):0}%";
    }

    public void ClearCopying()
    {
        if (!IsCopying) return;
        IsCopying = false;
        Status = "";
    }

    public void SetOutcome(ActionOutcome outcome, string? message)
    {
        IsCopying = false;
        _outcome = outcome;
        Status = outcome switch
        {
            ActionOutcome.Done => "✓ Done",
            ActionOutcome.Skipped => "Skipped: " + message,
            _ => "Error: " + message,
        };
        Raise(nameof(StatusBrush));
    }

    /// <summary>The rows of a saved run: what was planned for each path and how it went.</summary>
    public static List<RowViewModel> FromRecord(List<RecordItem> items)
    {
        SyncAction ActionOf(RecordItem i) => new()
        {
            Kind = i.K!.Value, Target = i.T, RelPath = i.P, FromRelPath = i.From, Reason = i.Why ?? "",
        };
        var movedAway = items.Where(i => i.K is not null && i.From is not null)
            .GroupBy(i => i.From!, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => ActionOf(g.First()), StringComparer.OrdinalIgnoreCase);

        var rows = new List<RowViewModel>(items.Count);
        foreach (var i in items)
        {
            var left = i.LS is { } ls ? new FileEntry(i.P, i.D, ls, i.LT, default) : null;
            var right = i.RS is { } rs ? new FileEntry(i.P, i.D, rs, i.RT, default) : null;
            var row = new RowViewModel(i.P, left, right);
            row.Apply(i.K is null ? null : ActionOf(i), movedAway.GetValueOrDefault(i.P),
                i.Conflict is null ? null : new Conflict(i.P, left, right, i.Conflict), i.Same);
            if (i.O is { } outcome) row.SetOutcome(outcome, i.M);
            rows.Add(row);
        }
        rows.Sort((x, y) => string.Compare(x.RelPath, y.RelPath, StringComparison.OrdinalIgnoreCase));
        return rows;
    }

    private static RowKind KindOf(SyncAction a) => (a.Kind, a.Target) switch
    {
        (ActionKind.Copy or ActionKind.CreateDir, Side.Right) => RowKind.ToRight,
        (ActionKind.Copy or ActionKind.CreateDir, Side.Left) => RowKind.ToLeft,
        (ActionKind.Move, Side.Right) => RowKind.MoveOnRight,
        (ActionKind.Move, Side.Left) => RowKind.MoveOnLeft,
        (ActionKind.Delete or ActionKind.DeleteDir, Side.Right) => RowKind.DeleteRight,
        _ => RowKind.DeleteLeft,
    };

    private static Brush Res(string key) => (Brush)Application.Current.Resources[key];

    /// <summary>Builds rows for every path seen on either side, matched up with the plan.</summary>
    public static List<RowViewModel> Build(AnalysisResult a)
    {
        var paths = new HashSet<string>(a.Left.Entries.Keys, StringComparer.OrdinalIgnoreCase);
        paths.UnionWith(a.Right.Entries.Keys);

        var rows = new List<RowViewModel>(paths.Count);
        foreach (var p in paths)
        {
            a.Left.Entries.TryGetValue(p, out var l);
            a.Right.Entries.TryGetValue(p, out var r);
            rows.Add(new RowViewModel(p, l, r));
        }
        rows.Sort((x, y) => string.Compare(x.RelPath, y.RelPath, StringComparison.OrdinalIgnoreCase));
        return rows;
    }
}
