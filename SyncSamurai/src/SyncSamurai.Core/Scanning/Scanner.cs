using SyncSamurai.Core.Models;
using SyncSamurai.Core.Vault;

namespace SyncSamurai.Core.Scanning;

/// <summary>Thrown when a side's root folder can't be reached (drive unplugged, NAS offline, ...).</summary>
public sealed class SideUnavailableException : Exception
{
    public SideUnavailableException(Side side, string path, string reason)
        : base($"{side} side is not available: {path} ({reason})")
    {
        Side = side; Path = path;
    }

    public Side Side { get; }
    public string Path { get; }
}

public sealed class ScanResult
{
    public required string Root { get; init; }
    public Dictionary<string, FileEntry> Entries { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Folders that could not be listed. Nothing under them may be treated as deleted,
    /// otherwise a permissions hiccup or network drop would wipe the other side.
    /// </summary>
    public List<string> UnreadableDirs { get; } = new();

    public List<string> Errors { get; } = new();
    public int SkippedLinks { get; set; }
    public long TotalBytes { get; set; }
}

/// <summary>How a side is scanned besides the filter.</summary>
public sealed record ScanOptions(LinkHandling Links = LinkHandling.Skip, bool VaultSide = false, bool ExcludeEmptyFolders = false)
{
    public static readonly ScanOptions Default = new();
}

public static class Scanner
{
    private static readonly EnumerationOptions EnumOptions = new()
    {
        RecurseSubdirectories = false,
        IgnoreInaccessible = false,
        AttributesToSkip = 0,
        ReturnSpecialDirectories = false,
    };

    public static ScanResult Scan(Side side, string root, PathFilter filter, CancellationToken ct = default, ScanOptions? options = null)
    {
        options ??= ScanOptions.Default;
        root = Path.GetFullPath(root);
        if (!Directory.Exists(root))
            throw new SideUnavailableException(side, root, "folder not found or not reachable");

        var result = new ScanResult { Root = root };
        var pending = new Stack<(string Rel, string Full)>();
        pending.Push(("", root));
        // Real folders already visited while following links, so a link loop is only walked once.
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { Normalize(root) };

        while (pending.Count > 0)
        {
            ct.ThrowIfCancellationRequested();
            var (relDir, fullDir) = pending.Pop();

            List<FileSystemInfo> items;
            try
            {
                items = new DirectoryInfo(fullDir).EnumerateFileSystemInfos("*", EnumOptions).ToList();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
            {
                if (relDir.Length == 0)
                    throw new SideUnavailableException(side, root, ex.Message);
                result.UnreadableDirs.Add(relDir);
                result.Errors.Add($"Cannot list '{fullDir}': {ex.Message}");
                continue;
            }

            foreach (var info in items)
            {
                string name = info.Name;
                bool isDir = info is DirectoryInfo;
                if (options.VaultSide && !isDir && name.EndsWith(VaultFile.Extension, StringComparison.OrdinalIgnoreCase))
                    name = name[..^VaultFile.Extension.Length];
                string rel = relDir.Length == 0 ? name : relDir + "\\" + name;
                FileAttributes attrs = info.Attributes;

                if (filter.IsExcluded(rel, isDir, attrs)) continue;

                // OneDrive/iCloud files and dedup files are reparse points too, but only real links have a target.
                if (attrs.HasFlag(FileAttributes.ReparsePoint) && LinkTargetOf(info) is { } linkTarget)
                {
                    ScanLink(info, rel, attrs, linkTarget, options.Links, filter, result, visited, pending);
                    continue;
                }

                if (isDir)
                {
                    // With include rules, folders are only containers; they get created as files need them.
                    if (!filter.HasIncludeRules)
                        result.Entries[rel] = new FileEntry(rel, true, 0, info.LastWriteTimeUtc.Ticks, attrs);
                    pending.Push((rel, info.FullName));
                }
                else
                {
                    long size = ((FileInfo)info).Length;
                    result.Entries[rel] = new FileEntry(rel, false, size, info.LastWriteTimeUtc.Ticks, attrs);
                    result.TotalBytes += size;
                }
            }
        }

        if (options.ExcludeEmptyFolders) RemoveEmptyFolders(result);
        return result;
    }

    /// <summary>A symbolic link or junction: skipped, recorded as a link, or followed, as the job asks.</summary>
    private static void ScanLink(FileSystemInfo info, string rel, FileAttributes attrs, string linkTarget, LinkHandling links,
        PathFilter filter, ScanResult result, HashSet<string> visited, Stack<(string Rel, string Full)> pending)
    {
        bool isDir = info is DirectoryInfo;
        switch (links)
        {
            case LinkHandling.Skip:
                result.SkippedLinks++;
                return;

            case LinkHandling.CopyLink:
                result.Entries[rel] = new FileEntry(rel, false, 0, info.LastWriteTimeUtc.Ticks,
                    attrs | (isDir ? FileAttributes.Directory : 0)) { LinkTarget = linkTarget };
                return;

            case LinkHandling.Follow:
                FileSystemInfo? real;
                try { real = info.ResolveLinkTarget(returnFinalTarget: true); }
                catch (IOException) { real = null; }
                if (real is null || !real.Exists)
                {
                    result.Errors.Add($"Link '{info.FullName}' points to something that doesn't exist; skipped.");
                    result.SkippedLinks++;
                    return;
                }
                if (real is DirectoryInfo rd)
                {
                    if (!visited.Add(Normalize(rd.FullName)))
                    {
                        result.Errors.Add($"Link '{info.FullName}' would loop back into a folder already scanned; skipped.");
                        result.SkippedLinks++;
                        return;
                    }
                    if (!filter.HasIncludeRules)
                        result.Entries[rel] = new FileEntry(rel, true, 0, rd.LastWriteTimeUtc.Ticks, rd.Attributes);
                    pending.Push((rel, rd.FullName));
                }
                else
                {
                    var rf = (FileInfo)real;
                    result.Entries[rel] = new FileEntry(rel, false, rf.Length, rf.LastWriteTimeUtc.Ticks, rf.Attributes);
                    result.TotalBytes += rf.Length;
                }
                return;
        }
    }

    /// <summary>Drops folders that hold no files anywhere below them.</summary>
    private static void RemoveEmptyFolders(ScanResult result)
    {
        var withFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var e in result.Entries.Values)
        {
            if (e.IsDir) continue;
            for (string? dir = ParentOf(e.RelPath); dir is not null && withFiles.Add(dir); dir = ParentOf(dir)) { }
        }
        foreach (var dir in result.Entries.Values.Where(e => e.IsDir && !withFiles.Contains(e.RelPath)).Select(e => e.RelPath).ToList())
            result.Entries.Remove(dir);
    }

    private static string? ParentOf(string rel)
    {
        int i = rel.LastIndexOf('\\');
        return i < 0 ? null : rel[..i];
    }

    private static string? LinkTargetOf(FileSystemInfo info)
    {
        try { return info.LinkTarget; }
        catch (IOException) { return null; }
    }

    private static string Normalize(string path) => Path.GetFullPath(path).TrimEnd('\\', '/');

    /// <summary>Reads one item fresh from disk, or null if it doesn't exist.</summary>
    public static FileEntry? Stat(string root, string relPath)
    {
        string full = Path.Combine(root, relPath);
        var fi = new FileInfo(full);
        if (fi.Exists) return new FileEntry(relPath, false, fi.Length, fi.LastWriteTimeUtc.Ticks, fi.Attributes);
        var di = new DirectoryInfo(full);
        if (di.Exists) return new FileEntry(relPath, true, 0, di.LastWriteTimeUtc.Ticks, di.Attributes);
        return null;
    }
}
