using SyncSamurai.Core.Models;
using SyncSamurai.Core.Scanning;

namespace SyncSamurai.Core.Planning;

/// <summary>
/// Compares both sides with the last-synced state and decides what to do with every path.
/// It never touches the disk (except for optional checksum reads), so its output can be shown before anything changes.
/// </summary>
public sealed class Planner
{
    private enum Status { Absent, Unchanged, Changed, Deleted }

    private readonly JobDefinition _job;
    private readonly long _tol;
    private readonly Func<FileEntry, FileEntry, bool>? _contentEqual;
    private readonly bool _vault;
    private readonly bool _checkAll;

    /// <param name="contentEqual">Optional: compares two same-size files by content (used when CompareChecksums is on).</param>
    /// <param name="checkAll">Compare the contents of every same-size pair, even when the times agree.</param>
    public Planner(JobDefinition job, Func<FileEntry, FileEntry, bool>? contentEqual = null, bool checkAll = false)
    {
        _job = job;
        _tol = TimeSpan.FromSeconds(Math.Max(0, job.TimeToleranceSeconds)).Ticks;
        _checkAll = checkAll && contentEqual is not null;
        _contentEqual = job.CompareChecksums || _checkAll ? contentEqual : null;
        _vault = Execution.Executor.VaultSideOf(job) is not null;
    }

    public SyncPlan Build(ScanResult left, ScanResult right, IReadOnlyDictionary<string, StateRecord> state)
    {
        var plan = new SyncPlan();
        var unreadable = left.UnreadableDirs.Concat(right.UnreadableDirs).ToList();

        var paths = new HashSet<string>(left.Entries.Keys, StringComparer.OrdinalIgnoreCase);
        paths.UnionWith(right.Entries.Keys);
        paths.UnionWith(state.Keys);

        foreach (string path in paths)
        {
            if (unreadable.Count > 0 && unreadable.Any(u => IsUnder(path, u)))
            {
                plan.SkippedUnreadable++;
                continue;
            }

            left.Entries.TryGetValue(path, out var l);
            right.Entries.TryGetValue(path, out var r);
            state.TryGetValue(path, out var s);

            if (l is null && r is null)
            {
                if (s is not null) plan.Forget.Add(path);
                continue;
            }

            if (l is not null && r is not null && l.IsDir != r.IsDir)
            {
                plan.Conflicts.Add(new Conflict(path, l, r, "file on one side, folder on the other"));
                continue;
            }

            if (l is not null && r is not null) PlanCaseRename(plan, l, r, s);

            if (_checkAll && s is not null && SilentlyDifferent(l, r, s)) PlanDifferentContent(plan, path, l!, r!);
            else if (_job.Direction == SyncDirection.TwoWay) PlanTwoWay(plan, path, l, r, s);
            else PlanOneWay(plan, path, l, r, s);
        }

        if (_job.DetectMoves) DetectMoves(plan, state);
        ApplySafetyLimits(plan, state);
        return plan;
    }

    /// <summary>Neither side looks changed since the last sync, yet the two files do not hold the same bytes.</summary>
    private bool SilentlyDifferent(FileEntry? l, FileEntry? r, StateRecord s) =>
        l is { IsDir: false } && r is { IsDir: false } && l.Size == r.Size
        && StatusOf(l, s, Side.Left) == Status.Unchanged && StatusOf(r, s, Side.Right) == Status.Unchanged
        && !_contentEqual!(l, r);

    private void PlanDifferentContent(SyncPlan plan, string path, FileEntry l, FileEntry r)
    {
        const string why = "contents differ although size and time match";
        if (_job.Direction == SyncDirection.TwoWay) ResolveConflict(plan, path, l, r, why);
        else if (!_job.IgnoreDestinationChanges)
        {
            bool fromLeft = _job.Direction == SyncDirection.LeftToRight;
            plan.Actions.Add(CopyTo(fromLeft ? Side.Right : Side.Left, path, fromLeft ? l : r, fromLeft ? r : l, why));
        }
    }

    // ---------- two-way ----------

    private void PlanTwoWay(SyncPlan plan, string path, FileEntry? l, FileEntry? r, StateRecord? s)
    {
        var ls = StatusOf(l, s, Side.Left);
        var rs = StatusOf(r, s, Side.Right);

        if (s is null)
        {
            if (l is not null && r is not null)
            {
                if (Same(l, r)) plan.RecordInSync.Add(Record(path, l, r));
                else ResolveConflict(plan, path, l, r, "different on both sides, never synced before");
            }
            else if (l is not null) plan.Actions.Add(CopyTo(Side.Right, path, l, null, "new on Left"));
            else plan.Actions.Add(CopyTo(Side.Left, path, r!, null, "new on Right"));
            return;
        }

        switch (ls, rs)
        {
            case (Status.Unchanged, Status.Unchanged):
                return;

            case (Status.Changed, Status.Unchanged):
                plan.Actions.Add(CopyTo(Side.Right, path, l!, r, "changed on Left"));
                return;
            case (Status.Unchanged, Status.Changed):
                plan.Actions.Add(CopyTo(Side.Left, path, r!, l, "changed on Right"));
                return;

            case (Status.Deleted, Status.Unchanged):
                if (_job.PropagateDeletes) plan.Actions.Add(DeleteOn(Side.Right, r!, "deleted on Left"));
                else plan.Actions.Add(CopyTo(Side.Left, path, r!, null, "deleted on Left, deletes not propagated: restoring"));
                return;
            case (Status.Unchanged, Status.Deleted):
                if (_job.PropagateDeletes) plan.Actions.Add(DeleteOn(Side.Left, l!, "deleted on Right"));
                else plan.Actions.Add(CopyTo(Side.Right, path, l!, null, "deleted on Right, deletes not propagated: restoring"));
                return;

            // A change always beats a delete: data is never lost to a conflicting delete.
            case (Status.Changed, Status.Deleted):
                plan.Actions.Add(CopyTo(Side.Right, path, l!, null, "changed on Left, deleted on Right"));
                return;
            case (Status.Deleted, Status.Changed):
                plan.Actions.Add(CopyTo(Side.Left, path, r!, null, "changed on Right, deleted on Left"));
                return;

            case (Status.Changed, Status.Changed):
                if (Same(l!, r!)) plan.RecordInSync.Add(Record(path, l!, r!));
                else ResolveConflict(plan, path, l!, r!, "changed on both sides");
                return;
        }
    }

    private void ResolveConflict(SyncPlan plan, string path, FileEntry l, FileEntry r, string why)
    {
        Side? winner = _job.Conflicts switch
        {
            ConflictPolicy.LeftWins => Side.Left,
            ConflictPolicy.RightWins => Side.Right,
            ConflictPolicy.NewerWins when l.MtimeTicksUtc > r.MtimeTicksUtc + _tol => Side.Left,
            ConflictPolicy.NewerWins when r.MtimeTicksUtc > l.MtimeTicksUtc + _tol => Side.Right,
            _ => null,
        };

        if (winner is null)
        {
            plan.Conflicts.Add(new Conflict(path, l, r, why));
            return;
        }

        var (src, dst) = winner == Side.Left ? (l, r) : (r, l);
        plan.Actions.Add(new SyncAction
        {
            Kind = ActionKind.Copy,
            Target = winner.Value.Other(),
            RelPath = path,
            Source = src,
            Expected = dst,
            RenameLoserFirst = _job.RenameConflictLoser,
            Reason = $"conflict ({why}): {winner} wins",
        });
    }

    // ---------- one-way (backup) ----------

    private void PlanOneWay(SyncPlan plan, string path, FileEntry? l, FileEntry? r, StateRecord? s)
    {
        Side srcSide = _job.Direction == SyncDirection.LeftToRight ? Side.Left : Side.Right;
        Side dstSide = srcSide.Other();
        var src = srcSide == Side.Left ? l : r;
        var dst = srcSide == Side.Left ? r : l;

        if (s is null)
        {
            if (src is null) return; // Exists only in the backup: not ours to manage, leave it alone.
            if (dst is null) plan.Actions.Add(CopyTo(dstSide, path, src, null, $"new on {srcSide}"));
            else if (Same(src, dst)) plan.RecordInSync.Add(Record(path, l!, r!));
            else plan.Actions.Add(CopyTo(dstSide, path, src, dst, $"differs: {srcSide} is the source"));
            return;
        }

        var srcStatus = StatusOf(src, s, srcSide);
        var dstStatus = StatusOf(dst, s, dstSide);

        if (src is null)
        {
            // Move mode removes source files on purpose: that must never delete the backup copy.
            if (_job.PropagateDeletes && !_job.MoveMode && dstStatus == Status.Unchanged)
                plan.Actions.Add(DeleteOn(dstSide, dst!, $"deleted on {srcSide}"));
            else
                plan.Forget.Add(path); // Keep the backup copy but stop tracking it.
            return;
        }

        if (dst is null)
        {
            if (_job.IgnoreDestinationChanges && srcStatus == Status.Unchanged) return; // deleted from the backup on purpose
            plan.Actions.Add(CopyTo(dstSide, path, src, null, $"missing on {dstSide}: restoring backup copy"));
            return;
        }

        if (srcStatus == Status.Unchanged && dstStatus == Status.Unchanged) return;
        if (srcStatus == Status.Unchanged && _job.IgnoreDestinationChanges) return; // edited in the backup: leave it
        if (Same(src, dst)) plan.RecordInSync.Add(Record(path, l!, r!));
        else plan.Actions.Add(CopyTo(dstSide, path, src, dst,
            srcStatus == Status.Unchanged ? $"changed on {dstSide}: reverting to {srcSide}" : $"changed on {srcSide}"));
    }

    // ---------- letter-case renames ----------

    /// <summary>
    /// Windows paths ignore letter case, so "notes.txt" and "NOTES.txt" are the same file to the planner.
    /// When only the case of a name differs, rename the other side to match: in a backup the source wins;
    /// two-way, the side that still has the name from the last sync is the one that gets renamed.
    /// Only the last part of the path is compared: a renamed parent folder gets its own action.
    /// </summary>
    private void PlanCaseRename(SyncPlan plan, FileEntry l, FileEntry r, StateRecord? s)
    {
        string ln = Path.GetFileName(l.RelPath), rn = Path.GetFileName(r.RelPath);
        if (string.Equals(ln, rn, StringComparison.Ordinal)) return;

        Side winner;
        if (_job.Direction == SyncDirection.LeftToRight) winner = Side.Left;
        else if (_job.Direction == SyncDirection.RightToLeft) winner = Side.Right;
        else
        {
            string? old = s is null ? null : Path.GetFileName(s.RelPath);
            if (string.Equals(old, rn, StringComparison.Ordinal)) winner = Side.Left;
            else if (string.Equals(old, ln, StringComparison.Ordinal)) winner = Side.Right;
            else return; // Never synced, or both renamed: no way to tell which name is wanted.
        }

        var (w, loser) = winner == Side.Left ? (l, r) : (r, l);
        string newName = Path.GetFileName(w.RelPath);
        plan.Actions.Add(new SyncAction
        {
            Kind = ActionKind.Move,
            Target = winner.Other(),
            RelPath = Path.Combine(Path.GetDirectoryName(loser.RelPath) ?? "", newName),
            FromRelPath = loser.RelPath,
            Source = w,
            Expected = loser,
            Reason = $"name changed to '{newName}' on {winner}",
        });
    }

    // ---------- move/rename detection ----------

    /// <summary>
    /// Pairs "new file q" with "deleted file p" when q looks exactly like p did at the last sync.
    /// Then p is renamed to q on the other side instead of copying q and deleting p,
    /// which saves re-copying big files that were only renamed or moved.
    /// </summary>
    private void DetectMoves(SyncPlan plan, IReadOnlyDictionary<string, StateRecord> state)
    {
        var deletes = plan.Actions
            .Where(a => a.Kind == ActionKind.Delete && a.Expected is { IsDir: false, Size: > 0 })
            .ToList();
        if (deletes.Count == 0) return;

        var byKey = deletes
            .GroupBy(a => (a.Target, a.Expected!.Size))
            .ToDictionary(g => g.Key, g => g.ToList());
        var used = new HashSet<SyncAction>();

        foreach (var copy in plan.Actions.Where(a => a.Kind == ActionKind.Copy && a.Expected is null
                     && a.Source is { IsDir: false, Size: > 0 } && !state.ContainsKey(a.RelPath)).ToList())
        {
            if (!byKey.TryGetValue((copy.Target, copy.Source!.Size), out var candidates)) continue;

            Side srcSide = copy.Target.Other();
            var matches = candidates.Where(d => !used.Contains(d)
                && state.TryGetValue(d.RelPath, out var snap)
                && Near(copy.Source.MtimeTicksUtc, srcSide == Side.Left ? snap.LMtime : snap.RMtime)).ToList();
            if (matches.Count != 1) continue; // Ambiguous or none: a plain copy is the safe choice.

            var del = matches[0];
            used.Add(del);
            plan.Actions.Remove(del);
            int i = plan.Actions.IndexOf(copy);
            plan.Actions[i] = new SyncAction
            {
                Kind = ActionKind.Move,
                Target = copy.Target,
                RelPath = copy.RelPath,
                FromRelPath = del.RelPath,
                Source = copy.Source,
                Expected = del.Expected,
                Reason = $"moved/renamed on {srcSide}",
            };
            plan.Forget.Add(del.RelPath);
        }
    }

    // ---------- safety ----------

    private void ApplySafetyLimits(SyncPlan plan, IReadOnlyDictionary<string, StateRecord> state)
    {
        int changes = plan.Actions.Count;
        if (_job.ChangeLimit > 0 && changes > _job.ChangeLimit)
        {
            plan.SafetyBlock = $"{changes} changes found, more than the job's limit of {_job.ChangeLimit}.";
            return;
        }

        int knownFiles = state.Values.Count(v => !v.IsDir);
        int fileChanges = plan.Actions.Count(a => a.Kind is ActionKind.Copy or ActionKind.Delete or ActionKind.Move);
        if (_job.MaxChangePercent > 0 && fileChanges >= 10 && knownFiles > 0
            && fileChanges * 100L > (long)knownFiles * _job.MaxChangePercent)
        {
            plan.SafetyBlock = $"{fileChanges} of {knownFiles} synced files would change " +
                               $"(more than the job's limit of {_job.MaxChangePercent}%).";
            return;
        }

        int fileDeletes = plan.Actions.Count(a => a.Kind == ActionKind.Delete);
        if (_job.MaxDeletePercent > 0 && fileDeletes >= 10 && knownFiles > 0
            && fileDeletes * 100L > (long)knownFiles * _job.MaxDeletePercent)
        {
            plan.SafetyBlock = $"{fileDeletes} of {knownFiles} synced files would be deleted " +
                               $"(more than {_job.MaxDeletePercent}%). Was a drive emptied or reformatted?";
        }
    }

    // ---------- helpers ----------

    private Status StatusOf(FileEntry? e, StateRecord? s, Side side)
    {
        if (s is null) return e is null ? Status.Absent : Status.Changed;
        if (e is null) return Status.Deleted;
        if (e.IsDir != s.IsDir) return Status.Changed;
        if (e.IsDir) return Status.Unchanged;
        long size = side == Side.Left ? s.LSize : s.RSize;
        long mtime = side == Side.Left ? s.LMtime : s.RMtime;
        return e.Size == size && Near(e.MtimeTicksUtc, mtime) ? Status.Unchanged : Status.Changed;
    }

    private bool Same(FileEntry a, FileEntry b)
    {
        if (a.IsDir || b.IsDir) return a.IsDir == b.IsDir;
        // Vault files are compressed/encrypted, so their size says nothing; SyncSamurai stamps them with the original's time.
        if (_vault) return Near(a.MtimeTicksUtc, b.MtimeTicksUtc);
        if (a.Size != b.Size) return false;
        if (!_checkAll && Near(a.MtimeTicksUtc, b.MtimeTicksUtc)) return true;
        return _contentEqual is not null && _contentEqual(a, b);
    }

    private bool Near(long t1, long t2) => Math.Abs(t1 - t2) <= _tol;

    private static bool IsUnder(string path, string dir) =>
        path.Equals(dir, StringComparison.OrdinalIgnoreCase)
        || (path.Length > dir.Length && path[dir.Length] == '\\' && path.StartsWith(dir, StringComparison.OrdinalIgnoreCase));

    private static StateRecord Record(string path, FileEntry l, FileEntry r) =>
        new(path, l.IsDir, l.Size, l.MtimeTicksUtc, r.Size, r.MtimeTicksUtc);

    private static SyncAction CopyTo(Side target, string path, FileEntry src, FileEntry? expected, string reason) => new()
    {
        Kind = src.IsDir ? ActionKind.CreateDir : ActionKind.Copy,
        Target = target,
        RelPath = path,
        Source = src,
        Expected = expected,
        Reason = reason,
    };

    private static SyncAction DeleteOn(Side target, FileEntry existing, string reason) => new()
    {
        Kind = existing.IsDir ? ActionKind.DeleteDir : ActionKind.Delete,
        Target = target,
        RelPath = existing.RelPath,
        Expected = existing,
        Reason = reason,
    };
}
