using SyncSamurai.Protocol;

namespace SyncSamurai.Agent;

public enum SyncStep { Upload, Download, DeleteOnPc, DeleteHere, Conflict }

public sealed record SyncAction(SyncStep Step, string Path, long Size);

/// <param name="Same">Files already equal on both sides.</param>
public sealed record SyncPlan(List<SyncAction> Actions, List<string> Same, string? Warning);

/// <summary>
/// Decides what a PC-to-device or two-way job has to copy, from what is here, what is on the PC and what both had after
/// the last run. It only deletes what it once saw on both sides, and holds back when a side suddenly looks empty.
/// </summary>
public static class SyncPlanner
{
    public static bool SameFile(JobFile a, JobFile b) => a.Size == b.Size && Math.Abs(a.MtimeUnixMs - b.MtimeUnixMs) <= 2000;

    public static SyncPlan Plan(string type, bool mirrorDeletes, IReadOnlyDictionary<string, JobFile> here, bool hereComplete,
        IReadOnlyDictionary<string, JobFile> pc, bool pcComplete, IReadOnlyDictionary<string, JobFile> last)
    {
        var actions = new List<SyncAction>();
        var same = new List<string>();
        foreach (var path in here.Keys.Union(pc.Keys, StringComparer.OrdinalIgnoreCase).OrderBy(p => p, StringComparer.OrdinalIgnoreCase))
        {
            here.TryGetValue(path, out var h);
            pc.TryGetValue(path, out var p);
            last.TryGetValue(path, out var l);
            if (h is not null && p is not null)
            {
                if (SameFile(h, p)) same.Add(path);
                else if (type == PcJob.ToDevice) actions.Add(new(SyncStep.Download, p.Path, p.Size));
                else
                {
                    bool changedHere = l is null || !SameFile(h, l), changedPc = l is null || !SameFile(p, l);
                    if (changedHere && !changedPc) actions.Add(new(SyncStep.Upload, h.Path, h.Size));
                    else if (changedPc && !changedHere) actions.Add(new(SyncStep.Download, p.Path, p.Size));
                    else actions.Add(new(SyncStep.Conflict, h.Path, h.Size + p.Size));
                }
            }
            else if (p is not null) // not here
            {
                if (type == PcJob.TwoWay && mirrorDeletes && l is not null && SameFile(p, l)) actions.Add(new(SyncStep.DeleteOnPc, p.Path, 0));
                else actions.Add(new(SyncStep.Download, p.Path, p.Size));
            }
            else if (h is not null) // not on the PC
            {
                bool wasThere = l is not null && SameFile(h, l);
                if (mirrorDeletes && wasThere) actions.Add(new(SyncStep.DeleteHere, h.Path, 0));
                else if (type == PcJob.TwoWay) actions.Add(new(SyncStep.Upload, h.Path, h.Size));
                // PC to device: files that were only ever here are left alone
            }
        }

        var warnings = new List<string>();
        // Nothing is deleted on the strength of a listing that may be missing files, or of a side that was emptied.
        void Hold(SyncStep step, bool otherComplete, int otherCount, string where)
        {
            int n = actions.Count(a => a.Step == step);
            if (n == 0) return;
            string? why = !otherComplete ? $"not everything {where} could be read"
                : otherCount == 0 ? $"every file {where} is gone"
                : n > Math.Max(20, last.Count / 2) ? $"{n} files disappeared {where} at once" : null;
            if (why is null) return;
            actions.RemoveAll(a => a.Step == step);
            warnings.Add($"Nothing was deleted: {why}.");
        }
        Hold(SyncStep.DeleteOnPc, hereComplete, here.Count, "on the device");
        Hold(SyncStep.DeleteHere, pcComplete, pc.Count, "on the PC");
        return new SyncPlan(actions, same, warnings.Count > 0 ? string.Join(" ", warnings) : null);
    }
}
