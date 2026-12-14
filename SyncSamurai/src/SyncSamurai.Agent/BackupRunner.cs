using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using SyncSamurai.Protocol;

namespace SyncSamurai.Agent;

public sealed record BackupReport(int Resources, int Checked, int Sent, long BytesSent, int Errors, int Recycled, List<string> Warnings)
{
    /// <summary>What the jobs of this run ask for when it is done; null means the setting for all jobs.</summary>
    public string? AfterBackup { get; init; }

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
    private static string _lastFailure = "";

    public static bool IsRunning => Running.CurrentCount == 0;
    public static string Progress { get; private set; } = "";

    public static Task<BackupReport> RunAsync(AgentConfig cfg, string? onlyResource, CancellationToken ct) =>
        RunCoreAsync(cfg, r => onlyResource is null || r.Name.Equals(onlyResource, StringComparison.OrdinalIgnoreCase), scheduled: true, automatic: false, ct);

    /// <summary>Backs up the jobs whose schedule has come round.</summary>
    public static Task<BackupReport> ScheduledAsync(AgentConfig cfg, IReadOnlyCollection<string> jobs, CancellationToken ct) =>
        RunCoreAsync(cfg, r => jobs.Contains(r.Name, StringComparer.OrdinalIgnoreCase), scheduled: true, automatic: true, ct);

    /// <summary>Syncs just these jobs (their files changed). The schedules are not affected.</summary>
    public static Task<BackupReport> SyncAsync(AgentConfig cfg, IReadOnlyCollection<string> jobs, CancellationToken ct) =>
        RunCoreAsync(cfg, r => jobs.Contains(r.Name, StringComparer.OrdinalIgnoreCase), scheduled: false, automatic: true, ct);

    private static async Task<BackupReport> RunCoreAsync(AgentConfig cfg, Func<ResourceConfig, bool> wanted, bool scheduled, bool automatic, CancellationToken ct)
    {
        if (!cfg.IsPaired) throw new ServerException("this device isn't paired with a SyncSamurai Pro PC yet");
        if (!await Running.WaitAsync(0, ct)) throw new ServerException("a backup is already running");
        ServerClient? client = null;
        var outer = ct;
        var stopToken = ct;
        bool told = false;
        void TellStarting(int files)
        {
            if (told || files == 0) return;
            told = true;
            RunMonitor.Notify(Notice.Info, "Backup started", $"{files:N0} file(s) to copy between this computer and {cfg.ServerName}.");
        }
        ProgressTracker? tracker = null;
        string targetsNote = "";   // said when the PC then can't be reached
        var names = new List<string>();
        try
        {
            // Jobs from the PC only run while this computer's user allows them.
            var resources = cfg.Resources.Where(r => r.Enabled && (r.PcJobId.Length == 0 || cfg.AllowPcJobs) && wanted(r)).ToList();
            names = resources.Select(r => r.Name).ToList();
            client = ServerClient.ForConfig(cfg);
            tracker = new ProgressTracker(client, resources.Select(r => r.Name));
            stopToken = ct = RunMonitor.Start(tracker, ct);

            var total = new Totals();
            var shared = cfg.SpeedLimitKBps > 0 ? new Throttle(cfg.SpeedLimitKBps * 1024L) : null;
            // A job with its own limit is held to that; the others share the one for all jobs.
            Throttle? Limit(ResourceConfig r) => r.SpeedLimitKBps is not { } own ? shared : own > 0 ? new Throttle(own * 1024L) : null;

            // Before anything is copied anywhere: an automatic run of a job with a limit stops if too much changed.
            var held = automatic ? await HoldBackAsync(client, resources, total, ct) : new HashSet<ResourceConfig>();
            // Extra targets first: they are on this computer's side, so they are copied even when the PC is away.
            var mirrored = await CopyToExtraTargetsAsync(resources.Where(r => !held.Contains(r)).ToList(), Limit, total, ct);
            if (mirrored.Count > 0)
                targetsNote = total.Errors == 0 && total.Warnings.Count == 0 ? ". The extra targets on this computer were still updated"
                    : ". Some extra targets had problems; see the log";
            await client.HelloAsync(new HelloRequest(Version, Platform, cfg.Resources.Where(r => r.Enabled).Select(r => r.Name).ToList()), ct);
            var run = new Run(client, tracker, Limit, TellStarting, total);
            foreach (var (res, job) in resources.Zip(tracker.Jobs))
            {
                using var own = RunMonitor.BeginJob(res.Name, ct);
                try
                {
                    own.Token.ThrowIfCancellationRequested();
                    if (held.Contains(res)) { LetBe(res.Name); tracker.Update(() => job.State = JobProgress.Skipped); continue; }
                    // A restore (or a second agent process) working in this folder has to finish first.
                    using var folder = AgentFolders.Claim(res.Name, res.Path, out var inUse);
                    if (folder is null) LeaveForLater(run, res, job, inUse!);
                    else if (res.Type.Length > 0) await RunPcJobAsync(run, res, job, own.Token);
                    else await BackUpAsync(run, res, job, mirrored.Contains(res), own.Token);
                }
                catch (OperationCanceledException) when (own.IsCancellationRequested && !ct.IsCancellationRequested)
                {
                    LetBe(res.Name);
                    tracker.Update(() => { job.State = JobProgress.Skipped; job.Ended = DateTime.UtcNow; });
                    AgentLog.Write($"[{res.Name}] stopped.");
                }
                finally { RunMonitor.EndJob(); }
            }
            var report = new BackupReport(resources.Count, total.Checked, total.Sent, total.Bytes, total.Errors, total.Recycled, total.Warnings)
            {
                AfterBackup = PowerControl.Wanted(cfg, resources),
            };
            Conclude(report, scheduled ? names : null, tracker);
            return report;
        }
        catch (OperationCanceledException) when (stopToken.IsCancellationRequested && !outer.IsCancellationRequested)
        {
            // Stopped by the person here: not a failure, and the schedule carries on from now.
            AgentConfig.Update(c => { c.LastRunUtc = DateTime.UtcNow; Schedule.Record(c, names, DateTime.UtcNow); c.LastResult = "Stopped by you"; });
            names.ForEach(LetBe);
            AgentLog.Write("Backup stopped.");
            tracker?.Finish(BackupProgress.Failed, "stopped by you");
            throw new ServerException("the backup was stopped");
        }
        catch (Exception ex) when (ex is ServerException or OperationCanceledException)
        {
            string msg = ex is OperationCanceledException ? "stopped" : ex.Message.TrimEnd('.') + targetsNote;
            AgentConfig.Update(c => { c.LastRunUtc = DateTime.UtcNow; c.LastResult = "Failed: " + msg; });
            AgentLog.Write("Backup failed: " + msg);
            tracker?.Finish(BackupProgress.Failed, msg);
            // The same trouble (the PC switched off, say) is mentioned once, not at every retry.
            if (ex is ServerException && msg != _lastFailure) RunMonitor.Notify(Notice.Problem, "Backup failed", msg);
            _lastFailure = msg;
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

    /// <summary>Records, logs and announces a run that went through.</summary>
    private static void Conclude(BackupReport report, List<string>? onSchedule, ProgressTracker tracker)
    {
            AgentConfig.Update(c =>
            {
                c.LastRunUtc = DateTime.UtcNow;
                if (onSchedule is not null) Schedule.Record(c, onSchedule, DateTime.UtcNow);
                c.LastResult = report.Summary;
            });
            AgentLog.Write("Backup finished: " + report.Summary);
            tracker.Finish(BackupProgress.Done, report.Summary);
            _lastFailure = "";
            if (report.Errors > 0 || report.Warnings.Count > 0) RunMonitor.Notify(Notice.Problem, "Backup finished with problems", report.Summary);
            else if (report.Sent > 0 || report.Recycled > 0) RunMonitor.Notify(Notice.Info, "Backup finished", report.Summary);
    }

    /// <summary>
    /// The jobs an automatic run leaves alone because more of their files changed or went than their limit allows: a
    /// sign of something gone wrong on this computer, which must not be copied over the good backup.
    /// </summary>
    private static async Task<HashSet<ResourceConfig>> HoldBackAsync(ServerClient client, List<ResourceConfig> resources, Totals total,
        CancellationToken ct)
    {
        var held = new HashSet<ResourceConfig>();
        foreach (var res in resources.Where(r => r.Type.Length == 0 && r.Auto?.MaxChangePercent > 0 && Directory.Exists(r.Path)))
        {
            List<RemoteFile> there;
            try { there = await client.FilesAsync(res.Name, ct); }
            catch (ServerException ex)
            {
                // Can't tell how much changed, so nothing is copied for this job this time.
                held.Add(res);
                total.Warnings.Add($"'{res.Name}' was left for later: the PC couldn't say what it holds ({ex.Message.TrimEnd('.')}).");
                continue;
            }
            var (files, errors) = Scan(res);
            if (TooMuchChanged(res, files, errors == 0, there) is not { } why) continue;
            held.Add(res);
            total.Warnings.Add($"'{res.Name}': {why}");
            AgentLog.Write($"[{res.Name}] {why}");
        }
        return held;
    }

    /// <summary>Why this job's limit stops the run, or null when it doesn't. Fewer than 10 changed files never do.</summary>
    public static string? TooMuchChanged(ResourceConfig res, IReadOnlyList<LocalFile> here, bool complete, IReadOnlyList<RemoteFile> there)
    {
        int limit = res.Auto?.MaxChangePercent ?? 0;
        if (limit <= 0 || there.Count == 0) return null;
        var known = there.GroupBy(f => f.Path, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
        int changed = here.Count(f => known.TryGetValue(f.Rel, out var old) && (old.Size != f.Size || Math.Abs(old.MtimeUnixMs - f.MtimeMs) > 2000));
        if (res.MirrorDeletes && complete) changed += known.Keys.Except(here.Select(f => f.Rel), StringComparer.Ordinal).Count();
        return changed < 10 || changed * 100L <= (long)known.Count * limit ? null
            : $"{changed} of {known.Count} files changed or were removed, more than the {limit}% this job allows. " +
              "Nothing was copied. Check the folder, then back the job up by hand to copy anyway.";
    }

    /// <summary>
    /// The changes seen so far in a job that was stopped or held back are not waiting any more, or the next look would
    /// start it straight again. The next change does.
    /// </summary>
    private static void LetBe(string job) => ChangeWatcher.BackedUp(job, DateTime.UtcNow);

    private static void LeaveForLater(Run run, ResourceConfig res, ProgressTracker.Job job, FolderInUse inUse)
    {
        run.Tracker.Update(() => job.State = JobProgress.Skipped);
        run.Total.Warnings.Add($"'{res.Name}' was left for later: {inUse.Owner} is using {inUse.Folder}.");
        AgentLog.Write($"[{res.Name}] left for later: {inUse.Owner} is using {inUse.Folder}");
    }

    /// <summary>What a run adds up to.</summary>
    private sealed class Totals
    {
        public int Checked, Sent, Errors, Recycled;
        public long Bytes;
        public List<string> Warnings { get; } = new();
    }

    /// <summary>What every job of one run shares.</summary>
    private sealed record Run(ServerClient Client, ProgressTracker Tracker, Func<ResourceConfig, Throttle?> Limit, Action<int> Starting, Totals Total);

    private static async Task<List<ResourceConfig>> CopyToExtraTargetsAsync(List<ResourceConfig> resources, Func<ResourceConfig, Throttle?> limit,
        Totals total, CancellationToken ct)
    {
        var mirrored = new List<ResourceConfig>();
        foreach (var res in resources.Where(r => r.Type.Length == 0 && r.ExtraTargets.Count > 0 && Directory.Exists(r.Path)))
        {
            using var folder = AgentFolders.Claim(res.Name, res.Path, out var busy);
            if (folder is null) continue;   // said below, with the PC's copy
            var (files, listErrors) = Scan(res);
            var m = await ExtraTargets.RunAsync(res, files, listErrors == 0, limit(res), p => Progress = p, ct);
            total.Sent += m.Copied;
            total.Bytes += m.Bytes;
            total.Recycled += m.Removed;
            total.Errors += m.Errors;
            total.Warnings.AddRange(m.Warnings);
            AgentLog.Write($"[{res.Name}] extra targets: {m.Copied} copied, {m.Removed} removed, {m.Errors} problem(s)");
            mirrored.Add(res);
        }
        return mirrored;
    }

    /// <summary>A job made on the PC: to this computer, or both ways.</summary>
    private static async Task RunPcJobAsync(Run run, ResourceConfig res, ProgressTracker.Job job, CancellationToken ct)
    {
        var (client, tracker, total) = (run.Client, run.Tracker, run.Total);
        var began = DateTime.UtcNow;
        tracker.Update(() => { job.State = JobProgress.Scanning; job.Started = began; });
        try
        {
            var done = await FolderSync.RunAsync(client, res, tracker, job, Exclusions(res), run.Limit(res), run.Starting, ct);
            total.Checked += done.Checked;
            total.Sent += done.Copied;
            total.Bytes += done.Bytes;
            total.Errors += done.Errors;
            total.Recycled += done.Removed;
            if (done.Warning is { } warning) { total.Warnings.Add($"'{res.Name}': {warning}"); AgentLog.Write($"[{res.Name}] {warning}"); }
            await client.JobDoneAsync(res.PcJobId, new JobDone(
                $"{res.Name}: {done.Checked} file(s), {done.Copied} copied, {done.Removed} removed" +
                (done.Errors > 0 ? $", {done.Errors} problem(s)" : "") + (done.Warning is { } w2 ? ". " + w2 : ""),
                done.Errors > 0 || done.Warning is not null), ct);
            ChangeWatcher.BackedUp(res.Name, done.InStepAt ?? began);
            tracker.Update(() => { job.State = JobProgress.Done; job.Ended = DateTime.UtcNow; });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException || ex is ServerException { Status: 404 or 409 })
        {
            total.Errors++;
            total.Warnings.Add($"'{res.Name}': {ex.Message}");
            AgentLog.Write($"[{res.Name}] {ex.Message}");
            tracker.Update(() => { job.State = JobProgress.Failed; job.Errors++; job.Ended = DateTime.UtcNow; });
        }
    }

    /// <summary>Whether a relative path (or a folder above it) is one the job leaves out.</summary>
    private static Func<string, bool> Exclusions(ResourceConfig res)
    {
        var excludes = res.Exclude.Select(Pattern.Parse).ToList();
        return rel => excludes.Any(p => p.Matches(rel.TrimEnd('/'), rel.EndsWith('/')))
            || rel.Split('/').SkipLast(1).Select((_, i) => string.Join('/', rel.Split('/').Take(i + 1))).Any(dir => excludes.Any(p => p.Matches(dir, true)));
    }

    /// <summary>A backup of a folder of this computer to the PC.</summary>
    private static async Task BackUpAsync(Run run, ResourceConfig res, ProgressTracker.Job job, bool hasExtraTargets, CancellationToken ct)
    {
        var (client, tracker, total) = (run.Client, run.Tracker, run.Total);
        if (!Directory.Exists(res.Path))
        {
            tracker.Update(() => job.State = JobProgress.Skipped);
            total.Warnings.Add($"'{res.Name}' isn't available ({res.Path}); skipped.");
            AgentLog.Write($"[{res.Name}] folder not found: {res.Path}");
            return;
        }
        Progress = $"{res.Name}: listing files…";
        var started = DateTime.UtcNow;
        tracker.Update(() => { job.State = JobProgress.Scanning; job.Started = started; });
        var (files, listErrors) = Scan(res);
        if (res.Auto?.WaitBeforeSyncSeconds is > 0 and var settle)
        {
            Progress = $"{res.Name}: waiting {settle} s, then checking again…";
            await Task.Delay(TimeSpan.FromSeconds(settle), ct);
            (files, listErrors) = Scan(res);
        }
        tracker.Update(() => { job.Files = files.Count; job.Bytes = files.Sum(f => f.Size); job.Errors = listErrors; });
        total.Errors += listErrors;
        total.Checked += files.Count;
        ManifestResponse manifest;
        try
        {
            manifest = await client.ManifestAsync(new ManifestRequest(res.Name,
                files.Select(f => new FileItem(f.Rel, f.Size, f.MtimeMs)).ToList(), Complete: listErrors == 0), ct);
        }
        catch (ServerException ex) when (ex.Status == 409) // a job on the PC is using the backup folder
        {
            tracker.Update(() => { job.State = JobProgress.Skipped; job.Ended = DateTime.UtcNow; });
            total.Warnings.Add($"'{res.Name}' was left for later: {ex.Message}");
            AgentLog.Write($"[{res.Name}] {ex.Message}");
            return;
        }
        AgentLog.Write($"[{res.Name}] {files.Count} files, {manifest.Needed.Count} to send");

        int failed = await SendAsync(run, res, job, manifest, files, ct);
        total.Errors += failed;
        FinishResponse fin;
        try { fin = await client.FinishAsync(new FinishRequest(manifest.SessionId, res.MirrorDeletes, listErrors + failed, null), ct); }
        catch (ServerException ex) when (ex.Status == 409)
        {
            tracker.Update(() => { job.State = JobProgress.Failed; job.Ended = DateTime.UtcNow; });
            total.Warnings.Add($"'{res.Name}' will be finished next time: {ex.Message}");
            return;
        }
        total.Recycled += fin.Recycled;
        if (hasExtraTargets)
            await client.BackupSetAsync(res.Name, new BackupSet(res.Name, ExtraTargets.IdOf(res), DateTime.UtcNow, Environment.MachineName,
                BackupSet.Describe(res.Path), res.ExtraTargets.Select(BackupSet.Describe).ToList(), 1), ct);
        ChangeWatcher.BackedUp(res.Name, started);
        tracker.Update(() => { job.State = JobProgress.Done; job.Ended = DateTime.UtcNow; });
        if (fin.Warning is { } w) { total.Warnings.Add(w); AgentLog.Write($"[{res.Name}] PC says: {w}"); }
    }

    /// <summary>Sends the files the PC asked for. Returns how many couldn't be sent.</summary>
    private static async Task<int> SendAsync(Run run, ResourceConfig res, ProgressTracker.Job job, ManifestResponse manifest,
        List<LocalFile> files, CancellationToken ct)
    {
        var tracker = run.Tracker;
        var byPath = files.ToDictionary(f => f.Rel, StringComparer.Ordinal);
        tracker.Update(() =>
        {
            job.State = JobProgress.Sending;
            job.FilesToSend = manifest.Needed.Count;
            job.BytesToSend = manifest.Needed.Sum(rel => byPath.TryGetValue(rel, out var n) ? n.Size : 0);
        });
        RunMonitor.Plan(res.Name, manifest.Needed.Where(byPath.ContainsKey).Select(rel => (rel, byPath[rel].Size, byPath[rel].MtimeMs, "send")));
        run.Starting(manifest.Needed.Count);
        int i = 0, failed = 0;
        foreach (var rel in manifest.Needed)
        {
            await RunMonitor.WaitWhilePausedAsync(ct);
            ct.ThrowIfCancellationRequested();
            i++;
            if (!byPath.TryGetValue(rel, out var f)) continue;
            Progress = $"{res.Name}: {i}/{manifest.Needed.Count} {rel}";
            tracker.File(rel);
            long before = job.BytesSent;
            RunMonitor.Copying(res.Name, rel, 0);
            void Sent(long done) { tracker.Update(() => job.BytesSent = before + done); RunMonitor.Copying(res.Name, rel, done); }
            try
            {
                // "done" counts what the PC already had of a half-sent file too, so the bar reaches the end
                run.Total.Bytes += await UploadAsync(run.Client, manifest.SessionId, res.Name, f, run.Limit(res), Sent, ct);
                run.Total.Sent++;
                tracker.Update(() => { job.FilesSent++; job.BytesSent = before + f.Size; });
                RunMonitor.Finished(res.Name, rel, true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException || ex is ServerException { Status: 422 or 404 or 409 })
            {
                failed++;
                tracker.Update(() => job.Errors++);
                RunMonitor.Finished(res.Name, rel, false, ex.Message);
                AgentLog.Write($"[{res.Name}] couldn't send '{rel}': {ex.Message}");
            }
        }
        return failed;
    }

    public sealed record LocalFile(string Rel, string Full, long Size, long MtimeMs);

    /// <summary>Lists the folder's files. Links are not followed (no loops, no leaving the folder).</summary>
    public static (List<LocalFile> Files, int Errors) Scan(ResourceConfig res)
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
            await RunMonitor.WaitWhilePausedAsync(ct);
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
        using var folder = AgentFolders.Claim("Restore", to, out var inUse)
            ?? throw new ServerException($"{inUse!.Owner} is using {inUse.Folder}; restore when that has finished");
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
            string tmp = SafeFiles.TempFor(target, ".ssagent-tmp");
            try
            {
                await using (var output = File.Create(tmp)) await client.DownloadAsync(resource, f.Path, output, ct);
                string sha;
                await using (var check = File.OpenRead(tmp)) sha = Convert.ToHexString(await SHA256.HashDataAsync(check, ct));
                if (!sha.Equals(f.Sha256, StringComparison.OrdinalIgnoreCase)) throw new IOException($"'{f.Path}' came back damaged");
                File.Move(tmp, target, overwrite: true);
            }
            finally { if (File.Exists(tmp)) File.Delete(tmp); }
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
public interface IThrottle { Task TakeAsync(int bytes, CancellationToken ct); }

/// <summary>Simple bytes-per-second limiter.</summary>
internal sealed class Throttle(long bytesPerSecond) : IThrottle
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
