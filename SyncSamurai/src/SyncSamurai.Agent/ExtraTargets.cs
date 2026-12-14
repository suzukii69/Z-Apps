using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using SyncSamurai.Protocol;

namespace SyncSamurai.Agent;

/// <param name="Free">Free space where the target is; null when it can't be told.</param>
public sealed record TargetSpaceLine(string Target, long Need, long? Free, string Drive, bool Fits, double? Fill = null, bool Within = true);

public sealed record SpaceAnswer(List<TargetSpaceLine> Targets, long TotalNeed, bool AllFit, string Summary);

public sealed record MirrorReport(int Copied, long Bytes, int Removed, int Errors, List<string> Warnings);

/// <summary>
/// Multi-target backups on a device: besides the SyncSamurai PC, a job can copy its folder to further folders that
/// this computer can reach (a second drive, a USB stick, a network share). This works without the PC.
/// </summary>
public static class ExtraTargets
{
    private const string Internal = "_ssync";
    private const string TempSuffix = ".ssagent-tmp";

    /// <summary>Why these targets can't go with this folder, or null.</summary>
    public static string? Check(string source, IReadOnlyList<string> targets)
    {
        static string Norm(string p) => FolderClaim.Normalize(p).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        var comparison = OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
        bool Overlap(string a, string b) => a.StartsWith(b, comparison) || b.StartsWith(a, comparison);
        var seen = new List<string> { Norm(source) };
        foreach (var target in targets)
        {
            if (!Path.IsPathFullyQualified(target)) return $"'{target}' needs to be a full path";
            if (SyncNames.WhyNotWritable(target, AgentConfig.Folder) is { } why) return $"'{target}' can't be a target: {why}.";
            string t = Norm(target);
            if (seen.Any(s => Overlap(s, t)))
                return $"'{target}' overlaps the folder being backed up or another target; each needs to be a folder of its own.";
            seen.Add(t);
        }
        return null;
    }

    /// <summary>What each target needs and has. The PC comes first and is left out of "Fits" when its space isn't known.</summary>
    public static SpaceAnswer Space(IReadOnlyList<(string Name, long Need, long? Free, long? Total, string Drive, double Limit)> targets)
    {
        var lines = targets.Select(t => new TargetSpaceLine(t.Name, t.Need, t.Free, t.Drive, t.Free is not { } f || t.Need <= f,
            t.Free is { } a && t.Total is { } b ? StorageLimit.After(b, a, t.Need) : null,
            t.Free is not { } c || t.Total is not { } d || StorageLimit.Allows(d, c, t.Need, t.Limit))).ToList();
        var over = lines.Where(l => l.Fits && !l.Within).Select(l => $"{l.Target} ({l.Fill:0.#}% full)").ToList();
        var crowded = lines.GroupBy(l => l.Drive, StringComparer.OrdinalIgnoreCase)
            .Where(g => g.Key.Length > 0 && g.Count() > 1 && g.All(l => l.Fits) && g.First().Free is { } free && g.Sum(l => l.Need) > free)
            .Select(g => g.Key).ToList();
        long total = lines.Sum(l => l.Need);
        var bad = lines.Where(l => !l.Fits).Select(l => l.Target).ToList();
        string whole = $"All {lines.Count} targets together need {Size(total)}.";
        string summary = bad.Count > 0 ? $"{whole} NOT ENOUGH SPACE on: {string.Join(", ", bad)}."
            : crowded.Count > 0 ? $"{whole} NOT ENOUGH SPACE: each target fits alone, but not all those on {string.Join(", ", crowded)} together."
            : over.Count > 0 ? $"{whole} OVER THE STORAGE LIMIT: {string.Join(", ", over)}."
            : lines.Any(l => l.Free is null) ? whole + " There is enough space where it could be checked."
            : whole + " There is enough space on every target.";
        return new SpaceAnswer(lines, total, bad.Count == 0 && crowded.Count == 0 && over.Count == 0, summary);
    }

    public static string Size(long b) => b >= 1L << 30 ? $"{b / (double)(1L << 30):N2} GB" : b >= 1 << 20 ? $"{b / 1048576.0:N1} MB" : $"{b / 1024.0:N0} KB";

    public static (long? Free, long? Total, string Drive) FreeAt(string folder)
    {
        try
        {
            string? there = Path.GetFullPath(folder);
            while (there is not null && !Directory.Exists(there)) there = Path.GetDirectoryName(there);
            if (there is null) return (null, null, "");
            var info = new DriveInfo(OperatingSystem.IsWindows() ? Path.GetPathRoot(there)! : there);
            return (info.AvailableFreeSpace, info.TotalSize, OperatingSystem.IsWindows() ? info.Name : MountOf(there));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { return (null, null, ""); }
    }

    private static string MountOf(string folder) =>
        DriveInfo.GetDrives().Select(d => d.Name)
            .Where(m => (folder + "/").StartsWith(m.TrimEnd('/') + "/", StringComparison.Ordinal))
            .OrderByDescending(m => m.Length).FirstOrDefault() ?? "/";

    // ---------- copying ----------

    private static string StateFile(string job, string target) => Path.Combine(AgentConfig.Folder, "mirror-state",
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(job + "\n" + target)))[..24] + ".json");

    private static string Local(string root, string rel)
    {
        string current = root;
        foreach (var segment in rel.Split('/'))
        {
            current = Path.Combine(current, segment);
            if (new DirectoryInfo(current).LinkTarget is not null) throw new IOException("links are not followed");
        }
        return current;
    }

    private static bool Ours(string rel) =>
        rel.Equals(Internal, StringComparison.OrdinalIgnoreCase) || rel.StartsWith(Internal + "/", StringComparison.OrdinalIgnoreCase)
        || !rel.Contains('/') && BackupSet.IsSetFile(rel);

    private static bool UpToDate(string file, BackupRunner.LocalFile f)
    {
        var there = new FileInfo(file);
        return there.Exists && there.Length == f.Size && Math.Abs(Api.ToUnixMs(there.LastWriteTimeUtc) - f.MtimeMs) <= 2000;
    }

    /// <summary>Bytes each target still needs for these files (all of them for an empty folder).</summary>
    public static long Needed(string target, IEnumerable<BackupRunner.LocalFile> files)
    {
        bool there = Directory.Exists(target);
        return files.Where(f => !there || !UpToDate(Path.Combine(target, f.Rel.Replace('/', Path.DirectorySeparatorChar)), f)).Sum(f => f.Size);
    }

    /// <summary>
    /// Brings every extra target of a job up to date. Only files this job copied are ever removed, and removed or replaced
    /// files are kept in the target's "_ssync\Recycle" for 30 days. A target that is away or full is left for next time.
    /// </summary>
    public static async Task<MirrorReport> RunAsync(ResourceConfig res, List<BackupRunner.LocalFile> files, bool complete, IThrottle? throttle,
        Action<string> progress, CancellationToken ct)
    {
        var tally = new Tally();
        var source = files.Where(f => !Ours(f.Rel)).ToList();
        for (int i = 0; i < res.ExtraTargets.Count; i++)
            await MirrorToAsync(res, i, source, complete, throttle, progress, tally, ct);
        return new MirrorReport(tally.Copied, tally.Bytes, tally.Removed, tally.Errors, tally.Warnings);
    }

    private sealed class Tally
    {
        public int Copied, Removed, Errors;
        public long Bytes;
        public List<string> Warnings { get; } = new();
    }

    private static async Task MirrorToAsync(ResourceConfig res, int i, List<BackupRunner.LocalFile> source, bool complete,
        IThrottle? throttle, Action<string> progress, Tally tally, CancellationToken ct)
    {
        string target = res.ExtraTargets[i];
        string label = $"Target {i + 2}";   // the PC is target 1
        void Warn(string why) { tally.Warnings.Add($"'{res.Name}' {label} ({target}): {why}"); AgentLog.Write($"[{res.Name}] {label} ({target}): {why}"); }

        if (Check(res.Path, new[] { target }) is { } problem) { Warn(problem); return; }
        if (!Directory.Exists(target)) { Warn("not there (drive not plugged in or share offline?); left for next time."); return; }
        using var folder = AgentFolders.Claim(res.Name, target, out var inUse);
        if (folder is null) { Warn($"{inUse!.Owner} is using it; left for next time."); return; }

        string stateFile = StateFile(res.Name, target);
        var had = new HashSet<string>(StringComparer.Ordinal);
        try { had.UnionWith(JsonSerializer.Deserialize<List<string>>(File.ReadAllText(stateFile)) ?? new()); }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException) { }

        string root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(target));
        var needed = source.Where(f => !UpToDate(Path.Combine(root, f.Rel.Replace('/', Path.DirectorySeparatorChar)), f)).ToList();
        long need = needed.Sum(f => f.Size);
        var (free, total, _) = FreeAt(root);
        if (free is { } room && need > room) { Warn($"not enough space: needs {Size(need)}, {Size(room)} free."); return; }
        if (free is { } a && total is { } b && !StorageLimit.Allows(b, a, need, res.MaxFillPercent))
        {
            Warn(StorageLimit.Refusal("the drive", b, a, need, res.MaxFillPercent));
            return;
        }

        string stamp = DateTime.Now.ToString("yyyy-MM-dd_HHmmss");
        void Keep(string full, string rel)
        {
            SafeFiles.Keep(full, Path.Combine(root, Internal, "Recycle"), stamp, rel);
        }

        var now = new HashSet<string>(had, StringComparer.Ordinal);
        try
        {
            await CopyNeededAsync(res, label, root, needed, Keep, now, throttle, progress, tally, ct);
            // Files that were already identical count as ours too, so a later deletion is followed.
            foreach (var f in source.Except(needed)) now.Add(f.Rel);

            if (res.MirrorDeletes && complete && source.Count > 0) FollowDeletes(source, had, now, root, Keep, Warn, tally);

            var set = new BackupSet(res.Name, IdOf(res), DateTime.UtcNow, Environment.MachineName, BackupSet.Describe(res.Path),
                res.ExtraTargets.Select(BackupSet.Describe).ToList(), i + 1);
            File.WriteAllText(Path.Combine(root, BackupSet.FileNameOf(IdOf(res))), set.ToJson());
            CleanRecycle(root);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Warn(ex.Message); tally.Errors++; }
        finally
        {
            Directory.CreateDirectory(Path.GetDirectoryName(stateFile)!);
            File.WriteAllText(stateFile, JsonSerializer.Serialize(now));
        }
    }

    private static async Task CopyNeededAsync(ResourceConfig res, string label, string root, List<BackupRunner.LocalFile> needed,
        Action<string, string> keep, HashSet<string> now, IThrottle? throttle, Action<string> progress, Tally tally, CancellationToken ct)
    {
        RunMonitor.Plan(res.Name, needed.Select(f => ($"{label}/{f.Rel}", f.Size, f.MtimeMs, "copy")));
        foreach (var f in needed)
        {
            await RunMonitor.WaitWhilePausedAsync(ct);
            ct.ThrowIfCancellationRequested();
            string shown = $"{label}/{f.Rel}";
            progress($"{res.Name} → {label}: {f.Rel}");
            try
            {
                string full = Local(root, f.Rel);
                Directory.CreateDirectory(Path.GetDirectoryName(full)!);
                string tmp = SafeFiles.TempFor(full, TempSuffix);
                try
                {
                    await CopyAsync(f.Full, tmp, throttle, done => RunMonitor.Copying(res.Name, shown, done), ct);
                    File.SetLastWriteTimeUtc(tmp, Api.FromUnixMs(f.MtimeMs));
                    if (File.Exists(full)) keep(full, f.Rel);
                    File.Move(tmp, full);
                }
                finally { if (File.Exists(tmp)) File.Delete(tmp); }
                now.Add(f.Rel);
                tally.Copied++;
                tally.Bytes += f.Size;
                RunMonitor.Finished(res.Name, shown, true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                tally.Errors++;
                RunMonitor.Finished(res.Name, shown, false, ex.Message);
                AgentLog.Write($"[{res.Name}] {label}: couldn't copy '{f.Rel}': {ex.Message}");
            }
        }
    }

    /// <summary>Moves aside what was deleted on this computer since the last run, unless it looks like a mistake.</summary>
    private static void FollowDeletes(List<BackupRunner.LocalFile> source, HashSet<string> had, HashSet<string> now, string root,
        Action<string, string> keep, Action<string> warn, Tally tally)
    {
        var present = source.Select(f => f.Rel).ToHashSet(StringComparer.Ordinal);
        var gone = had.Where(rel => !present.Contains(rel)).ToList();
        if (had.Count >= 20 && gone.Count * 2 > had.Count)
            warn($"{gone.Count} of {had.Count} files disappeared from this computer; the target kept them.");
        else
            foreach (var rel in gone)
            {
                try
                {
                    string full = Local(root, rel);
                    if (Api.IsSafeRelativePath(rel) && File.Exists(full)) { keep(full, rel); tally.Removed++; }
                    now.Remove(rel);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { tally.Errors++; }
            }
    }

    /// <summary>The same for a job every time: it names the backup set file.</summary>
    public static string IdOf(ResourceConfig res) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Environment.MachineName + "\n" + res.Name))).ToLowerInvariant()[..32];

    private static async Task CopyAsync(string from, string to, IThrottle? throttle, Action<long> done, CancellationToken ct)
    {
        await using var input = new FileStream(from, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 16, FileOptions.SequentialScan);
        await using var output = new FileStream(to, FileMode.Create, FileAccess.Write);
        var buffer = new byte[1 << 20];
        long total = 0;
        int n;
        while ((n = await input.ReadAsync(buffer, ct)) > 0)
        {
            await RunMonitor.WaitWhilePausedAsync(ct);
            if (throttle is not null) await throttle.TakeAsync(n, ct);
            await output.WriteAsync(buffer.AsMemory(0, n), ct);
            done(total += n);
        }
    }

    private static void CleanRecycle(string root)
    {
        string bin = Path.Combine(root, Internal, "Recycle");
        if (!Directory.Exists(bin)) return;
        foreach (var d in Directory.GetDirectories(bin))
            if (Directory.GetCreationTime(d) < DateTime.Now.AddDays(-30)) try { Directory.Delete(d, true); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    // ---------- restore ----------

    /// <summary>
    /// Copies a target (the folder holding <paramref name="setFile"/>) back. An empty <paramref name="to"/> means the
    /// folder it came from. Files already there are kept unless <paramref name="overwrite"/> is set.
    /// </summary>
    public static async Task<(int Restored, int Skipped, string To)> RestoreAsync(string setFile, string to, bool overwrite, CancellationToken ct)
    {
        var set = BackupSet.Read(setFile);
        string from = Path.GetDirectoryName(Path.GetFullPath(setFile))!;
        if (to.Trim().Length == 0) to = set.Source.Path;
        if (!Path.IsPathFullyQualified(to)) throw new IOException($"'{to}' needs to be a full path");
        if (Check(from, new[] { to }) is { } problem) throw new IOException(problem);
        Directory.CreateDirectory(to);
        using var folder = AgentFolders.Claim("Restore", to, out var inUse) ?? throw new IOException($"{inUse!.Owner} is using {inUse.Folder}");

        int restored = 0, skipped = 0;
        string root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(to));
        var stack = new Stack<string>();
        stack.Push(from);
        while (stack.Count > 0)
        {
            foreach (var e in new DirectoryInfo(stack.Pop()).EnumerateFileSystemInfos().ToList())
            {
                ct.ThrowIfCancellationRequested();
                if (e.LinkTarget is not null) continue;
                string rel = Path.GetRelativePath(from, e.FullName).Replace('\\', '/');
                if (Ours(rel)) continue;
                if (e is DirectoryInfo) { stack.Push(e.FullName); continue; }
                string full = Local(root, rel);
                if (File.Exists(full) && !overwrite) { skipped++; continue; }
                Directory.CreateDirectory(Path.GetDirectoryName(full)!);
                string tmp = SafeFiles.TempFor(full, TempSuffix);
                try
                {
                    await CopyAsync(e.FullName, tmp, null, _ => { }, ct);
                    File.SetLastWriteTimeUtc(tmp, e.LastWriteTimeUtc);
                    File.Move(tmp, full, overwrite: true);
                }
                finally { if (File.Exists(tmp)) File.Delete(tmp); }
                restored++;
            }
        }
        return (restored, skipped, to);
    }
}
