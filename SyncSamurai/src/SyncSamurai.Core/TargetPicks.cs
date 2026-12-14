using SyncSamurai.Core.Scanning;

namespace SyncSamurai.Core;

/// <summary>
/// The targets ticked together in "Add targets", in the order they were ticked (which is the order they are filled).
/// A folder can't be ticked when it is, holds or sits inside the source, a target the job already has, or another tick.
/// </summary>
public sealed class TargetPicks
{
    private readonly string _source;
    private readonly IReadOnlyList<string> _existing;
    private readonly int _first;
    private readonly List<string> _chosen = new();

    /// <param name="source">The folder being backed up; empty while it hasn't been chosen yet.</param>
    /// <param name="existing">The targets the job already has and keeps.</param>
    /// <param name="first">The number of the first of them: 1, or 2 when the first target itself is being chosen.</param>
    public TargetPicks(string source, IReadOnlyList<string> existing, int first = 1)
    {
        _first = first;
        _source = source;
        _existing = existing;
    }

    public IReadOnlyList<string> Chosen => _chosen;
    public bool Contains(string path) => _chosen.Contains(path, StringComparer.OrdinalIgnoreCase);

    /// <summary>The number the target in this place of <see cref="Chosen"/> gets in the job.</summary>
    public int NumberOf(int index) => _existing.Count + _first + index;

    /// <summary>Why this folder can't be ticked, or null if it can (or already is).</summary>
    public string? WhyNot(string path)
    {
        if (Contains(path)) return null;
        if (_source.Length > 0 && Overlap(_source, path)) return "Overlaps the source";
        var targets = _existing.Concat(_chosen).ToList();
        for (int i = 0; i < targets.Count; i++)
            if (Overlap(targets[i], path))
                return Same(targets[i], path) ? $"Already target {i + _first}" : $"Overlaps target {i + _first}";
        return null;
    }

    public bool Tick(string path)
    {
        if (Contains(path) || WhyNot(path) is not null) return false;
        _chosen.Add(path);
        return true;
    }

    public void Untick(string path) => _chosen.RemoveAll(p => p.Equals(path, StringComparison.OrdinalIgnoreCase));
    public void Clear() => _chosen.Clear();

    // A drive named by its label and the same drive named by its letter are one place.
    private static string Real(string path) => VolumePath.TryResolve(path) ?? path;

    private static bool Overlap(string a, string b) => JobRules.CheckFolders(Real(a), Real(b)) is not null;

    private static bool Same(string a, string b) =>
        Real(a).TrimEnd('\\').Equals(Real(b).TrimEnd('\\'), StringComparison.OrdinalIgnoreCase);
}
