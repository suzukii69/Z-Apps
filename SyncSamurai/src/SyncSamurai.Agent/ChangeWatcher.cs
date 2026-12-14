namespace SyncSamurai.Agent;

/// <summary>
/// Watches the folders of the enabled jobs and remembers which ones changed since they were last backed up. The daemon
/// uses it to sync as files change (if switched on), and tells the PC about it either way.
/// </summary>
public static class ChangeWatcher
{
    private sealed record Watch(string Path, string Excludes, FileSystemWatcher Watcher);

    private static readonly object Gate = new();
    private static readonly Dictionary<string, Watch> Watches = new(StringComparer.OrdinalIgnoreCase);
    private static readonly Dictionary<string, (DateTime First, DateTime Last)> Dirty = new(StringComparer.OrdinalIgnoreCase);
    private static readonly HashSet<string> Failed = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The jobs with changes that are not on the PC yet.</summary>
    public static List<string> Changed { get { lock (Gate) return Dirty.Keys.Order().ToList(); } }

    /// <summary>Makes the watchers match the settings. Cheap when nothing changed; call it now and then.</summary>
    public static void Apply(AgentConfig cfg)
    {
        var wanted = cfg.IsPaired
            ? cfg.Resources.Where(r => r.Enabled && r.Type != SyncSamurai.Protocol.PcJob.ToDevice && (r.PcJobId.Length == 0 || cfg.AllowPcJobs)).DistinctBy(r => r.Name, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(r => r.Name, StringComparer.OrdinalIgnoreCase)
            : new Dictionary<string, ResourceConfig>(StringComparer.OrdinalIgnoreCase);
        lock (Gate)
        {
            foreach (var (name, w) in Watches.ToList())
                if (!wanted.TryGetValue(name, out var r) || r.Path != w.Path || string.Join("|", r.Exclude) != w.Excludes || !Directory.Exists(w.Path))
                {
                    w.Watcher.Dispose();
                    Watches.Remove(name);
                }
            foreach (var name in Dirty.Keys.Where(n => !wanted.ContainsKey(n)).ToList()) Dirty.Remove(name);
            foreach (var (name, r) in wanted)
                if (!Watches.ContainsKey(name) && Directory.Exists(r.Path)) Start(name, r);
        }
    }

    private static void Start(string name, ResourceConfig r)
    {
        FileSystemWatcher? w = null;
        try
        {
            var excludes = r.Exclude.Select(Pattern.Parse).ToList();
            string root = new DirectoryInfo(r.Path).FullName;
            w = new FileSystemWatcher(root)
            {
                IncludeSubdirectories = true,
                InternalBufferSize = 64 * 1024,
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite | NotifyFilters.Size,
            };
            void Seen(string full, bool contentsChange)
            {
                // A folder is reported as "changed" whenever something inside it is; that something is reported too.
                if (contentsChange && Directory.Exists(full)) return;
                if (!IsLeftOut(root, full, excludes)) Mark(name, DateTime.UtcNow);
            }
            w.Created += (_, e) => Seen(e.FullPath, false);
            w.Deleted += (_, e) => Seen(e.FullPath, false);
            w.Changed += (_, e) => Seen(e.FullPath, true);
            w.Renamed += (_, e) => { Seen(e.OldFullPath, false); Seen(e.FullPath, false); };
            w.Error += (_, _) => Mark(name, DateTime.UtcNow); // too many changes to follow one by one: back up the lot
            w.EnableRaisingEvents = true;
            Watches[name] = new Watch(r.Path, string.Join("|", r.Exclude), w);
            Failed.Remove(name);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            w?.Dispose();
            if (Failed.Add(name)) AgentLog.Write($"[{name}] can't watch this folder for changes ({ex.Message}); the schedule still backs it up.");
        }
    }

    private static bool IsLeftOut(string root, string full, List<Pattern> excludes)
    {
        string rel = Path.GetRelativePath(root, full).Replace('\\', '/');
        if (rel == "." || rel.EndsWith(".ssagent-tmp", StringComparison.OrdinalIgnoreCase)) return true;
        var parts = rel.Split('/');
        for (int i = 1; i <= parts.Length; i++)
        {
            string sub = string.Join('/', parts.Take(i));
            bool isDir = i < parts.Length || Directory.Exists(full);
            if (excludes.Any(p => p.Matches(sub, isDir))) return true;
        }
        return false;
    }

    public static void Mark(string job, DateTime when)
    {
        lock (Gate) Dirty[job] = Dirty.TryGetValue(job, out var d) ? (d.First, when) : (when, when);
    }

    /// <summary>
    /// Jobs worth syncing now: nothing new for <paramref name="quiet"/> (so a file still being written is not sent half
    /// done), or changing without a pause for <paramref name="longest"/>.
    /// </summary>
    public static List<string> Ready(DateTime now, Func<string, TimeSpan> quiet, TimeSpan longest)
    {
        lock (Gate) return Dirty.Where(d => quiet(d.Key) is var still && (now - d.Value.Last >= still
            || now - d.Value.First >= (still * 2 > longest ? still * 2 : longest))).Select(d => d.Key).ToList();
    }

    /// <summary>A backup of this job that started at <paramref name="startedUtc"/> finished.</summary>
    public static void BackedUp(string job, DateTime startedUtc)
    {
        lock (Gate)
        {
            if (!Dirty.TryGetValue(job, out var d)) return;
            if (d.Last <= startedUtc) Dirty.Remove(job);
            else Dirty[job] = (startedUtc, d.Last); // changed again while it was being sent
        }
    }

    public static void Stop()
    {
        lock (Gate)
        {
            foreach (var w in Watches.Values) w.Watcher.Dispose();
            Watches.Clear();
            Dirty.Clear();
            Failed.Clear();
        }
    }
}
