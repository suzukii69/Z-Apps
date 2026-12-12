using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using SyncSamurai.Protocol;

namespace SyncSamurai.Agent;

public sealed record BackupReport(int Resources, int Checked, int Sent, long BytesSent, int Errors, int Recycled, List<string> Warnings)
{
    public string Summary =>
        $"{Checked} file(s) checked, {Sent} sent ({BytesSent / 1048576.0:N1} MB)" +
        (Recycled > 0 ? $", {Recycled} removed on the PC (kept in Recycle)" : "") +
        (Errors > 0 ? $", {Errors} could not be read" : "") +
        (Warnings.Count > 0 ? ". " + string.Join(" ", Warnings) : "");
}

/// <summary>Backs up this machine's chosen folders to the SyncSamurai PC.</summary>
public sealed class BackupRunner
{
    private static readonly SemaphoreSlim Running = new(1, 1);

    public static bool IsRunning => Running.CurrentCount == 0;
    public static string Progress { get; private set; } = "";

    public static Task<BackupReport> RunAsync(AgentConfig cfg, string? onlyResource, CancellationToken ct) =>
        RunCoreAsync(cfg, r => onlyResource is null || r.Name.Equals(onlyResource, StringComparison.OrdinalIgnoreCase), full: onlyResource is null, ct);

    /// <summary>Syncs just these jobs (their files changed). The schedule for full backups is not affected.</summary>
    public static Task<BackupReport> SyncAsync(AgentConfig cfg, IReadOnlyCollection<string> jobs, CancellationToken ct) =>
        RunCoreAsync(cfg, r => jobs.Contains(r.Name, StringComparer.OrdinalIgnoreCase), full: false, ct);

    private static async Task<BackupReport> RunCoreAsync(AgentConfig cfg, Func<ResourceConfig, bool> wanted, bool full, CancellationToken ct)
    {
        if (!cfg.IsPaired) throw new ServerException("this device isn't paired with a SyncSamurai PC yet");
        if (!await Running.WaitAsync(0, ct)) throw new ServerException("a backup is already running");
        ServerClient? client = null;
        ProgressTracker? tracker = null;
        try
        {
            // Jobs from the PC only run while this computer's user allows them.
            var resources = cfg.Resources.Where(r => r.Enabled && (r.PcJobId.Length == 0 || cfg.AllowPcJobs) && wanted(r)).ToList();
            client = ServerClient.ForConfig(cfg);
            await client.HelloAsync(new HelloRequest(Version, Platform, cfg.Resources.Where(r => r.Enabled).Select(r => r.Name).ToList()), ct);
            tracker = new ProgressTracker(client, resources.Select(r => r.Name));

            int checkedCount = 0, sent = 0, errors = 0, recycled = 0;
            long bytes = 0;
            var warnings = new List<string>();
            var throttle = cfg.SpeedLimitKBps > 0 ? new Throttle(cfg.SpeedLimitKBps * 1024L) : null;
            foreach (var (res, job) in resources.Zip(tracker.Jobs))
            {
                if (res.Type.Length > 0)
                {
                    var began = DateTime.UtcNow;
                    tracker.Update(() => { job.State = JobProgress.Scanning; job.Started = began; });
                    try
                    {
                        var excludes = res.Exclude.Select(Pattern.Parse).ToList();
                        bool Excluded(string rel) => excludes.Any(p => p.Matches(rel.TrimEnd('/'), rel.EndsWith('/')))
                            || rel.Split('/').SkipLast(1).Select((_, i) => string.Join('/', rel.Split('/').Take(i + 1))).Any(dir => excludes.Any(p => p.Matches(dir, true)));
                        var done = await FolderSync.RunAsync(client, res, tracker, job, Excluded, throttle, ct);
                        checkedCount += done.Checked;
                        sent += done.Copied;
                        bytes += done.Bytes;
                        errors += done.Errors;
                        recycled += done.Removed;
                        if (done.Warning is { } warning) { warnings.Add($"'{res.Name}': {warning}"); AgentLog.Write($"[{res.Name}] {warning}"); }
                        await client.JobDoneAsync(res.PcJobId, new JobDone(
                            $"{res.Name}: {done.Checked} file(s), {done.Copied} copied, {done.Removed} removed" +
                            (done.Errors > 0 ? $", {done.Errors} problem(s)" : "") + (done.Warning is { } w2 ? ". " + w2 : ""),
                            done.Errors > 0 || done.Warning is not null), ct);
                        ChangeWatcher.BackedUp(res.Name, done.InStepAt ?? began);
                        tracker.Update(() => { job.State = JobProgress.Done; job.Ended = DateTime.UtcNow; });
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException || ex is ServerException { Status: 404 or 409 })
                    {
                        errors++;
                        warnings.Add($"'{res.Name}': {ex.Message}");
                        AgentLog.Write($"[{res.Name}] {ex.Message}");
                        tracker.Update(() => { job.State = JobProgress.Failed; job.Errors++; job.Ended = DateTime.UtcNow; });
                    }
                    continue;
                }
                if (!Directory.Exists(res.Path))
                {
                    tracker.Update(() => job.State = JobProgress.Skipped);
                    warnings.Add($"'{res.Name}' isn't available ({res.Path}); skipped.");
                    AgentLog.Write($"[{res.Name}] folder not found: {res.Path}");
                    continue;
                }
                Progress = $"{res.Name}: listing files…";
                var started = DateTime.UtcNow;
                tracker.Update(() => { job.State = JobProgress.Scanning; job.Started = started; });
                var (files, listErrors) = Scan(res);
                tracker.Update(() => { job.Files = files.Count; job.Bytes = files.Sum(f => f.Size); job.Errors = listErrors; });
                errors += listErrors;
                checkedCount += files.Count;
                var manifest = await client.ManifestAsync(new ManifestRequest(res.Name,
                    files.Select(f => new FileItem(f.Rel, f.Size, f.MtimeMs)).ToList(), Complete: listErrors == 0), ct);
                AgentLog.Write($"[{res.Name}] {files.Count} files, {manifest.Needed.Count} to send");

                var byPath = files.ToDictionary(f => f.Rel, StringComparer.Ordinal);
                tracker.Update(() =>
                {
                    job.State = JobProgress.Sending;
                    job.FilesToSend = manifest.Needed.Count;
                    job.BytesToSend = manifest.Needed.Sum(rel => byPath.TryGetValue(rel, out var n) ? n.Size : 0);
                });
                int i = 0;
                int resErrors = listErrors;
                foreach (var rel in manifest.Needed)
                {
                    ct.ThrowIfCancellationRequested();
                    i++;
                    if (!byPath.TryGetValue(rel, out var f)) continue;
                    Progress = $"{res.Name}: {i}/{manifest.Needed.Count} {rel}";
                    tracker.File(rel);
                    long before = job.BytesSent;
                    try
                    {
                        // "done" counts what the PC already had of a half-sent file too, so the bar reaches the end
                        bytes += await UploadAsync(client, manifest.SessionId, res.Name, f, throttle, done => tracker.Update(() => job.BytesSent = before + done), ct);
                        sent++;
                        tracker.Update(() => { job.FilesSent++; job.BytesSent = before + f.Size; });
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException || ex is ServerException { Status: 422 or 404 })
                    {
                        resErrors++;
                        tracker.Update(() => job.Errors++);
                        AgentLog.Write($"[{res.Name}] couldn't send '{rel}': {ex.Message}");
                    }
                }
                errors += resErrors - listErrors;
                var fin = await client.FinishAsync(new FinishRequest(manifest.SessionId, res.MirrorDeletes, resErrors, null), ct);
                recycled += fin.Recycled;
                ChangeWatcher.BackedUp(res.Name, started);
                tracker.Update(() => { job.State = JobProgress.Done; job.Ended = DateTime.UtcNow; });
                if (fin.Warning is { } w) { warnings.Add(w); AgentLog.Write($"[{res.Name}] PC says: {w}"); }
            }
            var report = new BackupReport(resources.Count, checkedCount, sent, bytes, errors, recycled, warnings);
            AgentConfig.Update(c =>
            {
                c.LastRunUtc = DateTime.UtcNow;
                if (full) c.LastSuccessUtc = DateTime.UtcNow;
                c.LastResult = report.Summary;
            });
            AgentLog.Write("Backup finished: " + report.Summary);
            tracker.Finish(BackupProgress.Done, report.Summary);
            return report;
        }
        catch (Exception ex) when (ex is ServerException or OperationCanceledException)
        {
            string msg = ex is OperationCanceledException ? "stopped" : ex.Message;
            AgentConfig.Update(c => { c.LastRunUtc = DateTime.UtcNow; c.LastResult = "Failed: " + msg; });
            AgentLog.Write("Backup failed: " + msg);
            tracker?.Finish(BackupProgress.Failed, msg);
            throw;
        }
        catch (Exception ex)
        {
            tracker?.Finish(BackupProgress.Failed, ex.Message);
            throw;
        }
        finally
        {
            if (tracker is not null) await tracker.DisposeAsync();
            client?.Dispose();
            Progress = "";
            Running.Release();
        }
    }

    private sealed record LocalFile(string Rel, string Full, long Size, long MtimeMs);

    /// <summary>Lists the folder's files. Links are not followed (no loops, no leaving the folder).</summary>
    private static (List<LocalFile> Files, int Errors) Scan(ResourceConfig res)
    {
        var excludes = res.Exclude.Select(Pattern.Parse).ToList();
        var list = new List<LocalFile>();
        int errors = 0;
        var stack = new Stack<string>();
        // The long form of the path, as the listed files will have it: a short form (PROGRA~1) would cut the names wrongly.
        string full = new DirectoryInfo(res.Path).FullName;
        stack.Push(full);
        string root = full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        while (stack.Count > 0)
        {
            string dir = stack.Pop();
            IEnumerable<FileSystemInfo> entries;
            try { entries = new DirectoryInfo(dir).EnumerateFileSystemInfos().ToList(); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                errors++;
                AgentLog.Write($"[{res.Name}] can't read folder '{dir}': {ex.Message}");
                continue;
            }
            foreach (var e in entries)
            {
                if (e.LinkTarget is not null) continue;
                string rel = e.FullName[(root.Length + 1)..].Replace('\\', '/');
                bool isDir = e is DirectoryInfo;
                if (excludes.Any(p => p.Matches(rel, isDir))) continue;
                if (isDir) { stack.Push(e.FullName); continue; }
                if (OperatingSystem.IsWindows() && e.Attributes.HasFlag(FileAttributes.Offline)) continue; // cloud placeholder
                if (!Api.IsSafeRelativePath(rel)) continue;
                var fi = (FileInfo)e;
                list.Add(new LocalFile(rel, fi.FullName, fi.Length, Api.ToUnixMs(fi.LastWriteTimeUtc)));
            }
        }
        return (list, errors);
    }

    private static async Task<long> UploadAsync(ServerClient client, string sessionId, string resource, LocalFile f, Throttle? throttle, Action<long> progress, CancellationToken ct)
    {
        // Open allowing others to keep writing: a file in use is still backed up (as it is right now).
        await using var fs = new FileStream(f.Full, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 16, FileOptions.SequentialScan);
        if (fs.Length != f.Size) throw new IOException("the file changed while backing up; it will be sent next time");
        string sha = Convert.ToHexString(await SHA256.HashDataAsync(fs, ct));
        var state = await client.StartUploadAsync(new UploadStart(sessionId, resource, f.Rel, f.Size, f.MtimeMs, sha), ct);
        long sentBytes = 0;
        var buffer = new byte[Api.ChunkBytes];
        while (!state.Done)
        {
            fs.Seek(state.Offset, SeekOrigin.Begin);
            int n = await fs.ReadAtLeastAsync(buffer, (int)Math.Min(buffer.Length, f.Size - state.Offset), throwOnEndOfStream: false, ct);
            if (n == 0 && state.Offset < f.Size) throw new IOException("the file got shorter while backing up");
            if (throttle is not null) await throttle.TakeAsync(n, ct);
            state = await client.SendChunkAsync(state.UploadId, state.Offset, buffer.AsMemory(0, n), ct);
            sentBytes += n;
            progress(state.Done ? f.Size : state.Offset);
        }
        return sentBytes;
    }

    // ---------- restore ----------

    /// <summary>Downloads a resource from the PC into <paramref name="to"/> (never overwrites without <paramref name="overwrite"/>).</summary>
    public static async Task<(int Restored, int Skipped)> RestoreAsync(AgentConfig cfg, string resource, string to, bool overwrite, CancellationToken ct)
    {
        using var client = ServerClient.ForConfig(cfg);
        var files = await client.FilesAsync(resource, ct);
        int restored = 0, skipped = 0;
        string root = Path.GetFullPath(to).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        foreach (var f in files)
        {
            string target = Path.GetFullPath(Path.Combine(root, f.Path.Replace('/', Path.DirectorySeparatorChar)));
            if (!target.StartsWith(root, StringComparison.Ordinal)) { skipped++; continue; }
            if (File.Exists(target) && !overwrite) { skipped++; continue; }
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            string tmp = target + ".ssagent-tmp";
            await using (var output = File.Create(tmp)) await client.DownloadAsync(resource, f.Path, output, ct);
            string sha;
            await using (var check = File.OpenRead(tmp)) sha = Convert.ToHexString(await SHA256.HashDataAsync(check, ct));
            if (!sha.Equals(f.Sha256, StringComparison.OrdinalIgnoreCase)) { File.Delete(tmp); throw new IOException($"'{f.Path}' came back damaged"); }
            File.Move(tmp, target, overwrite: true);
            File.SetLastWriteTimeUtc(target, Api.FromUnixMs(f.MtimeUnixMs));
            restored++;
        }
        return (restored, skipped);
    }

    public static string Version => AppVersion.Text;

    public static string Platform =>
        OperatingSystem.IsWindows() ? "Windows" : OperatingSystem.IsMacOS() ? "macOS" : OperatingSystem.IsLinux() ? "Linux" : "Other";
}

/// <summary>Exclude patterns: "*.tmp" (any file), "Cache/" (folders named Cache), "Photos/2019/**" (from the top).</summary>
internal sealed class Pattern
{
    private readonly Regex _re;
    private readonly bool _dirOnly;
    private readonly bool _anchored;

    private Pattern(Regex re, bool dirOnly, bool anchored) { _re = re; _dirOnly = dirOnly; _anchored = anchored; }

    public static Pattern Parse(string p)
    {
        p = p.Trim().Replace('\\', '/');
        bool dirOnly = p.EndsWith('/');
        p = p.Trim('/');
        bool anchored = p.Contains('/');
        string rx = "^" + Regex.Escape(p).Replace(@"\*\*", "\u0001").Replace(@"\*", "[^/]*").Replace(@"\?", "[^/]").Replace("\u0001", ".*") + "$";
        return new Pattern(new Regex(rx, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant), dirOnly, anchored);
    }

    public bool Matches(string rel, bool isDir)
    {
        if (_dirOnly && !isDir) return false;
        return _anchored ? _re.IsMatch(rel) : _re.IsMatch(rel[(rel.LastIndexOf('/') + 1)..]);
    }
}

/// <summary>Simple bytes-per-second limiter.</summary>
internal sealed class Throttle(long bytesPerSecond)
{
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private long _taken;

    public async Task TakeAsync(int bytes, CancellationToken ct)
    {
        _taken += bytes;
        double due = (double)_taken / bytesPerSecond;
        double wait = due - _clock.Elapsed.TotalSeconds;
        if (wait > 0) await Task.Delay(TimeSpan.FromSeconds(wait), ct);
    }
}
