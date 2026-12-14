using System.Security.Cryptography;
using SyncSamurai.Protocol;

namespace SyncSamurai.Agent;

/// <summary>One backed-up item on the PC ("Documents"), as the Restore page lists it.</summary>
public sealed record BackupItem(string Name, int Files, long Bytes, long NewestMs, string OriginalPath, bool OriginalExists);

/// <summary>One folder or file inside an item, one level at a time.</summary>
public sealed record BackupEntry(string Name, string Path, bool IsFolder, int Files, long Bytes, long MtimeMs);

/// <summary>What to get back and where to put it. <see cref="Where"/> is "new" (a dated folder in Documents), "original" or "custom".
/// <see cref="Conflict"/> is "skip", "replace" or "both" (keep both: the restored file gets a dated name).</summary>
public sealed record RestoreOptions(string Resource, List<string>? Selected, string Where, string? Custom, bool NameFolder, string Conflict);

public sealed record RestorePlan(string Destination, int Files, long Bytes, int Identical, int Different, bool WholeItem);

public sealed record RestoreResult(int Restored, int Identical, int Skipped, int Renamed, string Destination, List<string> Failed);

/// <summary>
/// Restore from the PC: shows what has been backed up, and puts it back in a place that cannot hurt what is already there
/// (a new dated folder by default), or where it came from, or in a folder of the user's choice.
/// </summary>
public static class RestoreEngine
{
    private static readonly SemaphoreSlim Busy = new(1, 1);

    /// <summary>What a restore in progress is doing, for the page.</summary>
    public static string Status { get; private set; } = "";

    /// <summary>The folder of the last restore: the only one the page may ask to open.</summary>
    public static string LastDestination { get; private set; } = "";

    public static string DocumentsFolder
    {
        get
        {
            string d = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
            return d.Length > 0 ? d : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        }
    }

    public static async Task<List<BackupItem>> ItemsAsync(AgentConfig cfg, CancellationToken ct)
    {
        using var client = ServerClient.ForConfig(cfg);
        var items = new List<BackupItem>();
        foreach (var name in (await client.ResourcesAsync(ct)).OrderBy(n => n, StringComparer.CurrentCultureIgnoreCase))
        {
            var files = await client.FilesAsync(name, ct);
            string original = cfg.Resources.FirstOrDefault(r => r.Name.Equals(name, StringComparison.OrdinalIgnoreCase))?.Path ?? "";
            items.Add(new BackupItem(name, files.Count, files.Sum(f => f.Size), files.Count == 0 ? 0 : files.Max(f => f.MtimeUnixMs),
                original, original.Length > 0 && Directory.Exists(original)));
        }
        return items;
    }

    /// <summary>The folders and files directly inside <paramref name="folder"/> ("" is the top of the item).</summary>
    public static async Task<List<BackupEntry>> BrowseAsync(AgentConfig cfg, string resource, string folder, CancellationToken ct)
    {
        using var client = ServerClient.ForConfig(cfg);
        var files = await client.FilesAsync(resource, ct);
        folder = folder.Length == 0 || folder.EndsWith('/') ? folder : folder + "/";
        var entries = new List<BackupEntry>();
        foreach (var group in files.Where(f => f.Path.StartsWith(folder, StringComparison.Ordinal))
                     .GroupBy(f => f.Path[folder.Length..].Split('/')[0]))
        {
            var members = group.ToList();
            bool isFolder = members.Any(m => m.Path[folder.Length..].Contains('/'));
            entries.Add(new BackupEntry(group.Key, isFolder ? folder + group.Key + "/" : folder + group.Key, isFolder, members.Count,
                members.Sum(m => m.Size), members.Max(m => m.MtimeUnixMs)));
        }
        return entries.OrderByDescending(e => e.IsFolder).ThenBy(e => e.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
    }

    private static List<RemoteFile> Pick(List<RemoteFile> files, List<string>? selected) =>
        selected is null || selected.Count == 0 ? files
            : files.Where(f => selected.Any(s => s.EndsWith('/') ? f.Path.StartsWith(s, StringComparison.Ordinal) : f.Path == s)).ToList();

    private static string Size(long bytes)
    {
        string[] units = ["B", "KB", "MB", "GB", "TB"];
        double v = Math.Max(0, bytes);
        int u = 0;
        while (v >= 1024 && u < units.Length - 1) { v /= 1024; u++; }
        return u == 0 ? $"{v:0} B" : $"{v:0.0} {units[u]}";
    }

    private static string SafeName(string s)
    {
        var bad = Path.GetInvalidFileNameChars();
        string r = new(s.Select(c => bad.Contains(c) ? '_' : c).ToArray());
        r = r.Trim().TrimEnd('.');
        return r.Length == 0 ? "Restored" : r;
    }

    /// <summary>The folder the files go into. "new" gets the date and time of <paramref name="now"/>.</summary>
    public static string Destination(AgentConfig cfg, RestoreOptions o, DateTime now)
    {
        switch (o.Where)
        {
            case "original":
                var res = cfg.Resources.FirstOrDefault(r => r.Name.Equals(o.Resource, StringComparison.OrdinalIgnoreCase));
                if (res is null || res.Path.Length == 0) throw new InvalidOperationException($"'{o.Resource}' is not one of this computer's current jobs, so it has no original folder. Pick another place.");
                return Path.GetFullPath(res.Path);
            case "custom":
                if (string.IsNullOrWhiteSpace(o.Custom) || !Path.IsPathFullyQualified(o.Custom.Trim()))
                    throw new InvalidOperationException("Choose a folder (a full path) to restore into.");
                string custom = Path.GetFullPath(o.Custom.Trim());
                return o.NameFolder ? Path.Combine(custom, SafeName(o.Resource)) : custom;
            default:
                return Path.Combine(DocumentsFolder, "SyncSamurai Restore", now.ToString("yyyy-MM-dd HHmm"), SafeName(o.Resource));
        }
    }

    private static string TargetOf(string root, string path)
    {
        string target = Path.GetFullPath(Path.Combine(root, path.Replace('/', Path.DirectorySeparatorChar)));
        if (!target.StartsWith(root, StringComparison.Ordinal)) throw new IOException($"'{path}' points outside the restore folder");
        return target;
    }

    private static string Root(string destination) => Path.GetFullPath(destination).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;

    /// <summary>A quick guess for the preview. A restore itself compares the contents.</summary>
    private static bool LooksSame(string target, RemoteFile f)
    {
        var info = new FileInfo(target);
        return info.Exists && info.Length == f.Size && Math.Abs((info.LastWriteTimeUtc - Api.FromUnixMs(f.MtimeUnixMs)).TotalSeconds) < 3;
    }

    private static async Task<bool> SameContentAsync(string target, RemoteFile f, CancellationToken ct)
    {
        if (new FileInfo(target).Length != f.Size) return false;
        await using var stream = File.OpenRead(target);
        return Convert.ToHexString(await SHA256.HashDataAsync(stream, ct)).Equals(f.Sha256, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>What a restore would do, without doing it.</summary>
    public static async Task<RestorePlan> PlanAsync(AgentConfig cfg, RestoreOptions o, CancellationToken ct)
    {
        using var client = ServerClient.ForConfig(cfg);
        var all = await client.FilesAsync(o.Resource, ct);
        var files = Pick(all, o.Selected);
        string dest = Destination(cfg, o, DateTime.Now);
        string root = Root(dest);
        int identical = 0, different = 0;
        if (o.Where != "new" && Directory.Exists(dest))
            foreach (var f in files)
            {
                string target;
                try { target = TargetOf(root, f.Path); } catch (IOException) { continue; }
                if (!File.Exists(target)) continue;
                if (LooksSame(target, f)) identical++; else different++;
            }
        string shown = o.Where == "new" ? Path.Combine(DocumentsFolder, "SyncSamurai Restore", "<date and time of the restore>", SafeName(o.Resource)) : dest;
        return new RestorePlan(shown, files.Count, files.Sum(f => f.Size), identical, different, files.Count == all.Count);
    }

    public static async Task<RestoreResult> RunAsync(AgentConfig cfg, RestoreOptions o, CancellationToken ct)
    {
        if (!await Busy.WaitAsync(0, ct)) throw new InvalidOperationException("A restore is already running.");
        try
        {
            using var client = ServerClient.ForConfig(cfg);
            var files = Pick(await client.FilesAsync(o.Resource, ct), o.Selected);
            if (files.Count == 0) throw new InvalidOperationException("There is nothing to restore with that choice.");
            string dest = Destination(cfg, o, DateTime.Now);
            string root = Root(dest);
            using var folder = AgentFolders.Claim("Restore", dest, out var inUse)
                ?? throw new InvalidOperationException($"{inUse!.Owner} is using {inUse.Folder}. Restore when that has finished.");
            Directory.CreateDirectory(dest);
            LastDestination = dest;
            string stamp = DateTime.Now.ToString("yyyy-MM-dd");
            int restored = 0, identical = 0, skipped = 0, renamed = 0, index = 0;
            var failed = new List<string>();
            long total = files.Sum(f => f.Size), done = 0;
            foreach (var f in files)
            {
                ct.ThrowIfCancellationRequested();
                index++;
                Status = $"Restoring {index} of {files.Count}: {f.Path}  ({Size(done)} of {Size(total)})";
                try
                {
                    string target = TargetOf(root, f.Path);
                    if (File.Exists(target))
                    {
                        if (await SameContentAsync(target, f, ct)) { identical++; done += f.Size; continue; }
                        if (o.Conflict == "skip") { skipped++; done += f.Size; continue; }
                        if (o.Conflict == "both")
                        {
                            string dir = Path.GetDirectoryName(target)!, name = Path.GetFileNameWithoutExtension(target), ext = Path.GetExtension(target);
                            string candidate = Path.Combine(dir, $"{name} (restored {stamp}){ext}");
                            for (int n = 2; File.Exists(candidate); n++) candidate = Path.Combine(dir, $"{name} (restored {stamp} {n}){ext}");
                            target = candidate;
                            renamed++;
                        }
                    }
                    Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                    string tmp = SafeFiles.TempFor(target, ".ssagent-tmp");
                    try
                    {
                        await using (var output = File.Create(tmp)) await client.DownloadAsync(o.Resource, f.Path, output, ct);
                        string sha;
                        await using (var check = File.OpenRead(tmp)) sha = Convert.ToHexString(await SHA256.HashDataAsync(check, ct));
                        if (!sha.Equals(f.Sha256, StringComparison.OrdinalIgnoreCase)) throw new IOException("it came back damaged");
                        File.Move(tmp, target, overwrite: true);
                    }
                    finally { if (File.Exists(tmp)) File.Delete(tmp); }
                    File.SetLastWriteTimeUtc(target, Api.FromUnixMs(f.MtimeUnixMs));
                    restored++;
                    done += f.Size;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ServerException)
                {
                    failed.Add($"{f.Path}: {ex.Message}");
                    done += f.Size;
                }
            }
            return new RestoreResult(restored, identical, skipped, renamed, dest, failed);
        }
        finally { Status = ""; Busy.Release(); }
    }
}
