using SyncSamurai.Core.Models;

namespace SyncSamurai.Core.Planning;

public enum ActionKind
{
    /// <summary>Copy a file from the other side onto <see cref="SyncAction.Target"/> (new or overwrite).</summary>
    Copy,
    /// <summary>Delete a file on Target (to Recycle if enabled).</summary>
    Delete,
    CreateDir,
    /// <summary>Remove a folder on Target, only if it's empty once the other actions are done.</summary>
    DeleteDir,
    /// <summary>Rename/move a file on Target from FromRelPath to RelPath (detected move: no re-copy).</summary>
    Move,
}

public sealed class SyncAction
{
    public required ActionKind Kind { get; init; }

    /// <summary>The side that gets changed.</summary>
    public required Side Target { get; init; }

    public required string RelPath { get; init; }

    /// <summary>For Move: the old path on Target.</summary>
    public string? FromRelPath { get; init; }

    /// <summary>For Copy: the file being copied (on the other side) as seen by Analyze.</summary>
    public FileEntry? Source { get; init; }

    /// <summary>What Target looked like at Analyze time (null = absent). Checked again before acting.</summary>
    public FileEntry? Expected { get; init; }

    /// <summary>For conflict resolutions: rename the losing file on Target instead of overwriting it.</summary>
    public bool RenameLoserFirst { get; init; }

    public string Reason { get; init; } = "";

    public long Bytes => Kind == ActionKind.Copy && Source is { IsDir: false } s ? s.Size : 0;

    public override string ToString() => Kind switch
    {
        ActionKind.Move => $"Move on {Target}: '{FromRelPath}' -> '{RelPath}' ({Reason})",
        ActionKind.Copy => $"Copy {Target.Other()} -> {Target}: '{RelPath}' ({Reason})",
        _ => $"{Kind} on {Target}: '{RelPath}' ({Reason})",
    };
}

/// <summary>A file changed on both sides that the job's conflict policy didn't resolve.</summary>
public sealed record Conflict(string RelPath, FileEntry? Left, FileEntry? Right, string Reason);

public sealed class SyncPlan
{
    public List<SyncAction> Actions { get; } = new();
    public List<Conflict> Conflicts { get; } = new();

    /// <summary>Paths found identical on both sides: recorded in state, nothing to copy.</summary>
    public List<StateRecord> RecordInSync { get; } = new();

    /// <summary>Paths gone from both sides (or no longer tracked): dropped from state.</summary>
    public List<string> Forget { get; } = new();

    /// <summary>Paths left untouched because a folder above them couldn't be read.</summary>
    public int SkippedUnreadable { get; set; }

    /// <summary>Set when a safety limit trips; Sync refuses to run unless forced.</summary>
    public string? SafetyBlock { get => StorageBlock ?? _safetyBlock; set => _safetyBlock = value; }
    private string? _safetyBlock;

    /// <summary>Set while the job's storage limit stops this plan; "sync anyway" does not pass it.</summary>
    public string? StorageBlock { get; set; }
    public bool StorageBlocked => StorageBlock is not null;

    public int CopyCount(Side target) => Actions.Count(a => a.Kind == ActionKind.Copy && a.Target == target);
    public int DeleteCount => Actions.Count(a => a.Kind is ActionKind.Delete or ActionKind.DeleteDir);
    public int MoveCount => Actions.Count(a => a.Kind == ActionKind.Move);
    public long BytesToCopy => Actions.Sum(a => a.Bytes);
    public long BytesToCopyTo(Side target) => Actions.Where(a => a.Target == target).Sum(a => a.Bytes);
    public bool HasWork => Actions.Count > 0 || RecordInSync.Count > 0 || Forget.Count > 0;
}
