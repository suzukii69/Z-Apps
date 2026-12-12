using SyncSamurai.Core.Models;

namespace SyncSamurai.Core.Planning;

public enum OverrideChoice
{
    /// <summary>Make the Right side match Left (copy Left over, or delete on Right if Left has no file).</summary>
    UseLeft,
    /// <summary>Make the Left side match Right.</summary>
    UseRight,
    /// <summary>Do nothing with this path in this run.</summary>
    Skip,
}

/// <summary>Lets the user change what happens to individual paths after Analyze (e.g. resolve a conflict by hand).</summary>
public static class PlanEditor
{
    public static void Override(SyncPlan plan, string relPath, OverrideChoice choice, FileEntry? left, FileEntry? right)
    {
        // Undo whatever was planned for this path. A detected move is undone completely,
        // so its old path is tracked again and reconsidered next run.
        foreach (var a in plan.Actions.Where(a => Same(a.RelPath, relPath) || Same(a.FromRelPath, relPath)).ToList())
        {
            plan.Actions.Remove(a);
            if (a.Kind == ActionKind.Move && a.FromRelPath is not null)
                plan.Forget.RemoveAll(f => Same(f, a.FromRelPath));
        }
        plan.Conflicts.RemoveAll(c => Same(c.RelPath, relPath));
        plan.RecordInSync.RemoveAll(r => Same(r.RelPath, relPath));

        if (choice == OverrideChoice.Skip) return;

        var (winner, target) = choice == OverrideChoice.UseLeft ? (left, Side.Right) : (right, Side.Left);
        var current = target == Side.Right ? right : left;
        string why = choice == OverrideChoice.UseLeft ? "you chose the Left version" : "you chose the Right version";

        if (winner is null)
        {
            if (current is null) return;
            plan.Actions.Add(new SyncAction
            {
                Kind = current.IsDir ? ActionKind.DeleteDir : ActionKind.Delete,
                Target = target, RelPath = relPath, Expected = current, Reason = why,
            });
            return;
        }

        if (winner.IsDir)
        {
            if (current is null)
                plan.Actions.Add(new SyncAction { Kind = ActionKind.CreateDir, Target = target, RelPath = relPath, Source = winner, Reason = why });
            return;
        }

        if (current is { IsDir: true }) return; // A folder is in the way: leave it for the user to sort out.

        plan.Actions.Add(new SyncAction
        {
            Kind = ActionKind.Copy, Target = target, RelPath = relPath, Source = winner, Expected = current, Reason = why,
        });
    }

    private static bool Same(string? a, string b) => a is not null && a.Equals(b, StringComparison.OrdinalIgnoreCase);
}
