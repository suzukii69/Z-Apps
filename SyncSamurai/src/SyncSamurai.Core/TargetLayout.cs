using SyncSamurai.Core.Models;
using SyncSamurai.Core.Planning;
using SyncSamurai.Core.Scanning;
using SyncSamurai.Core.State;
using SyncSamurai.Protocol;

namespace SyncSamurai.Core;

/// <summary>
/// "Fill in order": which target of a job each source file belongs on. The first target takes files until it reaches
/// the job's storage limit, then the next one. A file is never split, and stays on the drive it first went to.
/// Worked out before each run from what the targets hold now, and from what was synced to the ones that are away.
/// </summary>
public sealed class TargetLayout
{
    /// <summary>Kept free on every drive besides the copies and the temp file of the largest one.</summary>
    private const long Reserve = 64L * 1024 * 1024;
    private const int Nowhere = -1;

    private readonly Dictionary<string, int> _owner = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string>[] _held, _folders;
    private readonly long[] _need;

    private TargetLayout(int targets)
    {
        _need = new long[targets];
        _held = Enumerable.Range(0, targets).Select(_ => new HashSet<string>(StringComparer.OrdinalIgnoreCase)).ToArray();
        _folders = Enumerable.Range(0, targets).Select(_ => new HashSet<string>(StringComparer.OrdinalIgnoreCase)).ToArray();
    }

    /// <summary>Bytes this run will write to each target.</summary>
    public IReadOnlyList<long> Need => _need;

    public int UnplacedFiles { get; private set; }
    public long UnplacedBytes { get; private set; }

    /// <summary>Why some files have nowhere to go, or null when everything has a place.</summary>
    public string? Shortfall(double limit) => UnplacedFiles == 0 ? null
        : $"Not enough room on the targets: {UnplacedFiles:N0} file{(UnplacedFiles == 1 ? "" : "s")} ({Execution.Sizes.Bytes(UnplacedBytes)}) " +
          $"won't fit within the {StorageLimit.Percent(limit):0.#}% storage limit and will not be copied.";

    /// <summary>The id under which one target's history is kept. It follows the folder, not its place in the list.</summary>
    public static string StateKeyOf(JobDefinition job, string target) => $"{job.Id}-fill-{MultiTarget.HashOf(target)}";

    private sealed class Drive
    {
        public long? Total, Free;
        public long Used, Largest;

        public bool Takes(long size, double limit)
        {
            if (Free is not { } free) return true;
            if (Total is { } total && !StorageLimit.Allows(total, free, Used + size, limit)) return false;
            return Used + size + Math.Max(Largest, size) + Reserve <= free;
        }
    }

    private sealed class Target
    {
        public required int Index { get; init; }
        public required bool Connected { get; init; }
        public required Drive Drive { get; init; }
        public required Dictionary<string, FileEntry> Files { get; init; }
        public required HashSet<string> Recorded { get; init; }

        /// <summary>A file of this name that is still in the job's source was not renamed from here.</summary>
        public bool Holds(string path) => Files.TryGetValue(path, out var f) && !f.IsDir;
    }

    /// <summary>Scans the source and every connected target and gives each file its place. Changes nothing.</summary>
    public static TargetLayout Build(JobDefinition job, AppPaths? paths, CancellationToken ct = default)
    {
        var filter = new PathFilter(job.Filters);
        var source = Scanner.Scan(Side.Left, Path.GetFullPath(VolumePath.Resolve(job.LeftPath)), filter, ct,
            new ScanOptions(job.Links, false, job.Filters.ExcludeEmptyFolders));
        var targets = Read(job, paths, filter, ct);

        var layout = new TargetLayout(targets.Count);
        layout.Place(job, source, targets);
        layout.Note(source, targets, job);
        return layout;
    }

    private static List<Target> Read(JobDefinition job, AppPaths? paths, PathFilter filter, CancellationToken ct)
    {
        var drives = new Dictionary<string, Drive>(StringComparer.OrdinalIgnoreCase);
        var options = new ScanOptions(job.Links, Execution.Executor.VaultSideOf(job) == Side.Right, job.Filters.ExcludeEmptyFolders);
        return MultiTarget.TargetsOf(job).Select((path, i) =>
        {
            string? real = VolumePath.TryResolve(path) is { } r ? Path.GetFullPath(r) : null;
            bool exists = real is not null && Directory.Exists(real);
            bool connected = exists || (real is not null && job.CreateMissingFolders &&
                Directory.Exists(Path.GetDirectoryName(real.TrimEnd('\\', '/'))));
            var space = MultiTarget.Space(path, 0);
            // Targets on one drive share its room. A folder can be a drive of its own, so its size is part of the key.
            string key = $"{space.Drive}|{space.Total}|{space.Free}";
            if (!drives.TryGetValue(key, out var drive)) drives[key] = drive = new Drive { Total = space.Total, Free = space.Free };
            return new Target
            {
                Index = i,
                Connected = connected,
                Drive = drive,
                Files = exists ? Scanner.Scan(Side.Right, real!, filter, ct, options).Entries : new(StringComparer.OrdinalIgnoreCase),
                Recorded = Recorded(job, paths, path),
            };
        }).ToList();
    }

    private static HashSet<string> Recorded(JobDefinition job, AppPaths? paths, string target)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (paths is null) return set;
        string db = Path.Combine(paths.StateDir, StateKeyOf(job, target) + ".db");
        if (!File.Exists(db)) return set;
        using var store = new StateStore(db);
        set.UnionWith(store.LoadAll().Values.Where(r => !r.IsDir).Select(r => r.RelPath));
        return set;
    }

    private static bool SameVersion(JobDefinition job, FileEntry source, FileEntry copy) =>
        !copy.IsDir
        && (Execution.Executor.VaultSideOf(job) is not null || source.Size == copy.Size)
        && Math.Abs(source.MtimeTicksUtc - copy.MtimeTicksUtc) <= TimeSpan.FromSeconds(Math.Max(0, job.TimeToleranceSeconds)).Ticks;

    private void Place(JobDefinition job, ScanResult source, List<Target> targets)
    {
        var files = source.Entries.Values.Where(e => !e.IsDir).OrderBy(e => e.RelPath, StringComparer.OrdinalIgnoreCase).ToList();
        var changed = new List<FileEntry>();
        var added = new List<FileEntry>();

        // Files already where they belong take no new room, so they are settled first.
        foreach (var file in files)
        {
            var known = targets.OrderByDescending(t => t.Recorded.Contains(file.RelPath)).ToList();
            var current = known.FirstOrDefault(t => t.Files.TryGetValue(file.RelPath, out var c) && SameVersion(job, file, c));
            var away = known.FirstOrDefault(t => !t.Connected && t.Recorded.Contains(file.RelPath));
            if (current is not null) _owner[file.RelPath] = current.Index;
            else if (away is not null) _owner[file.RelPath] = away.Index; // wait for that drive, don't copy it elsewhere
            else if (targets.Any(t => t.Recorded.Contains(file.RelPath) || t.Holds(file.RelPath))) changed.Add(file);
            else added.Add(file);
        }

        foreach (var file in changed)
            Put(job, file, targets.OrderByDescending(t => t.Recorded.Contains(file.RelPath))
                .ThenByDescending(t => t.Holds(file.RelPath)).ThenBy(t => t.Index));

        var renamed = job.DetectMoves ? Orphans(source, targets) : new();
        foreach (var file in added)
        {
            // A renamed or moved file stays on its drive, where it is renamed instead of copied again.
            if (file.Size > 0 && renamed.TryGetValue(file.Size, out var candidates)
                && candidates.Where(c => SameVersion(job, file, c.Entry)).ToList() is [var only])
            {
                candidates.Remove(only);
                _owner[file.RelPath] = only.Target;
                continue;
            }
            Put(job, file, targets);
        }
    }

    private void Put(JobDefinition job, FileEntry file, IEnumerable<Target> inOrder)
    {
        var home = inOrder.FirstOrDefault(t => t.Connected && t.Drive.Takes(file.Size, job.MaxFillPercent));
        _owner[file.RelPath] = home?.Index ?? Nowhere;
        if (home is null)
        {
            UnplacedFiles++;
            UnplacedBytes += file.Size;
            return;
        }
        home.Drive.Used += file.Size;
        home.Drive.Largest = Math.Max(home.Drive.Largest, file.Size);
        _need[home.Index] += file.Size;
    }

    /// <summary>Files synced to a target that are no longer in the source under that name, by size.</summary>
    private static Dictionary<long, List<(int Target, FileEntry Entry)>> Orphans(ScanResult source, List<Target> targets) =>
        targets.SelectMany(t => t.Files.Values
                .Where(f => !f.IsDir && t.Recorded.Contains(f.RelPath) && !source.Entries.ContainsKey(f.RelPath))
                .Select(f => (Target: t.Index, Entry: f)))
            .GroupBy(x => x.Entry.Size).ToDictionary(g => g.Key, g => g.ToList());

    /// <summary>Notes the old copies to leave alone and the folders each target needs.</summary>
    private void Note(ScanResult source, List<Target> targets, JobDefinition job)
    {
        foreach (var target in targets)
        {
            foreach (var file in target.Files.Values)
            {
                if (file.IsDir || !source.Entries.TryGetValue(file.RelPath, out var original)) continue;
                if (!_owner.TryGetValue(file.RelPath, out int owner) || owner == target.Index) continue;
                // An old copy goes only once the file's new home really has the current one.
                if (owner == Nowhere || !targets[owner].Files.TryGetValue(file.RelPath, out var there) || !SameVersion(job, original, there))
                    _held[target.Index].Add(file.RelPath);
            }
        }

        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (path, owner) in _owner)
            foreach (var folder in FoldersAbove(path))
            {
                used.Add(folder);
                if (owner != Nowhere) _folders[owner].Add(folder);
            }
        // Folders with no files in them go with the first target.
        if (targets.FirstOrDefault(t => t.Connected) is { } first)
            foreach (var dir in source.Entries.Values.Where(e => e.IsDir && !used.Contains(e.RelPath)))
                foreach (var folder in FoldersAbove(dir.RelPath).Append(dir.RelPath))
                    _folders[first.Index].Add(folder);
    }

    private static IEnumerable<string> FoldersAbove(string path)
    {
        for (string? dir = Path.GetDirectoryName(path); !string.IsNullOrEmpty(dir); dir = Path.GetDirectoryName(dir))
            yield return dir;
    }

    /// <summary>Narrows one target's comparison to the files and folders that belong on it.</summary>
    public void Apply(int target, ScanResult source, ScanResult copy, IDictionary<string, StateRecord> state)
    {
        foreach (var (path, entry) in source.Entries.ToList())
        {
            bool there = copy.Entries.ContainsKey(path);
            bool keep = entry.IsDir ? there || _folders[target].Contains(path)
                : _owner.TryGetValue(path, out int owner) ? owner == target
                : there; // appeared since the layout was made: only where it already is
            if (!keep) source.Entries.Remove(path);
        }
        foreach (var path in _held[target])
        {
            source.Entries.Remove(path);
            copy.Entries.Remove(path);
            state.Remove(path);
        }
    }

    /// <summary>A file taken off a target because it is now on another was not deleted by anyone: say so.</summary>
    public void Relabel(SyncPlan plan)
    {
        for (int i = 0; i < plan.Actions.Count; i++)
        {
            var a = plan.Actions[i];
            if (a.Kind == ActionKind.Delete && _owner.ContainsKey(a.RelPath))
                plan.Actions[i] = new SyncAction
                {
                    Kind = a.Kind, Target = a.Target, RelPath = a.RelPath, Expected = a.Expected, Reason = "now on another target",
                };
        }
    }
}
