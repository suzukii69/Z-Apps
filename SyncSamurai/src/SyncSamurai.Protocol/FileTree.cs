namespace SyncSamurai.Protocol;

/// <summary>Lays a run's files out as a tree: each job, then its folders inside one another as on the drive, and the files.</summary>
public static class FileTree
{
    /// <param name="Key">What opens and closes it (jobs and folders only): the job's name, or "job\nfolder/path".</param>
    /// <param name="File">The file, or null for a job or folder line.</param>
    /// <param name="Files">Everything under a job or folder, however deep.</param>
    public sealed record Line<T>(string Key, string Name, int Depth, T? File, IReadOnlyList<T> Files, bool Open);

    private sealed class Folder<T>(string key, string name)
    {
        public readonly string Key = key, Name = name;
        public readonly Dictionary<string, Folder<T>> Folders = new(StringComparer.Ordinal);
        public readonly List<T> Files = new(), All = new();
    }

    /// <param name="folder">The file's folder inside its job, with "/" between the levels; empty at the top.</param>
    /// <param name="rank">0 copying, 1 waiting, 2 finished.</param>
    /// <param name="order">The order the user asked for; null lists folders and files together by name.</param>
    /// <param name="closed">Keys of the jobs and folders the user has closed.</param>
    /// <param name="current">
    /// The file being copied, to keep it at the top: the job and folders it is in come first, then those with files still
    /// to do, and in each folder the file being copied, the waiting ones, then the finished ones. Null keeps everything in place.
    /// </param>
    public static List<Line<T>> Build<T>(IReadOnlyList<T> files, Func<T, string> job, Func<T, string> folder, Func<T, string> name,
        Func<T, int> rank, Comparison<T>? order, ISet<string> closed, T? current) where T : class
    {
        var jobs = new Dictionary<string, Folder<T>>(StringComparer.Ordinal);
        var places = new Dictionary<string, Folder<T>>(StringComparer.Ordinal);   // every folder, by its key
        foreach (var f in files)
        {
            string j = job(f), path = folder(f);
            if (!jobs.TryGetValue(j, out var top)) jobs[j] = top = new(j, j);
            top.All.Add(f);
            var at = top;
            for (int start = 0; start < path.Length;)
            {
                int slash = path.IndexOf('/', start);
                int end = slash < 0 ? path.Length : slash;
                string key = j + "\n" + path[..end];
                if (!places.TryGetValue(key, out var next))
                {
                    places[key] = next = new(key, path[start..end]);
                    at.Folders[next.Name] = next;
                }
                next.All.Add(f);
                at = next;
                start = end + 1;
            }
            at.Files.Add(f);
        }

        var lines = new List<Line<T>>();
        void Add(Folder<T> node, int depth)
        {
            bool open = !closed.Contains(node.Key);
            lines.Add(new(node.Key, node.Name, depth, null, node.All, open));
            if (!open) return;

            var inside = new List<(string Name, Folder<T>? Sub, T? File)>();
            foreach (var f in node.Folders.Values) inside.Add((f.Name, f, null));
            foreach (var f in node.Files) inside.Add((name(f), null, f));
            var byName = StringComparer.CurrentCultureIgnoreCase;
            IEnumerable<(string Name, Folder<T>? Sub, T? File)> sorted = order is null
                ? inside.OrderBy(e => e.Name, byName)
                // In an order of the user's own, folders come first by name, then the files the way they asked.
                : inside.Where(e => e.Sub is not null).OrderBy(e => e.Name, byName)
                    .Concat(inside.Where(e => e.Sub is null).OrderBy(e => e.File!, Comparer<T>.Create(order)));
            if (current is not null)
                sorted = sorted.OrderBy(e => e.Sub is { } s ? (s.All.Contains(current) ? -1 : s.All.Min(rank)) : rank(e.File!));   // stable

            foreach (var e in sorted)
                if (e.Sub is { } sub) Add(sub, depth + 1);
                else lines.Add(new("", e.Name, depth + 1, e.File, [], true));
        }

        IEnumerable<Folder<T>> listed = jobs.Values;
        if (current is not null) listed = listed.OrderBy(j => j.All.Contains(current) ? -1 : j.All.Min(rank));
        foreach (var j in listed) Add(j, 0);
        return lines;
    }
}
