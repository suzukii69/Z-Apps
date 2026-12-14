using System.Security.Cryptography;
using System.Text.Json;
using SyncSamurai.Protocol;

namespace SyncSamurai.Agent;

/// <param name="InStepAt">Set when this folder held exactly what both sides agreed on at that moment.</param>
public sealed record SyncResult(int Checked, int Copied, long Bytes, int Errors, int Removed, string? Warning, DateTime? InStepAt);

/// <summary>Runs a PC-to-device or two-way job: compares this folder with the job's folder on the PC and copies.</summary>
internal static class FolderSync
{
    private sealed class State
    {
        public string Revision { get; set; } = "";
        public List<JobFile> Files { get; set; } = new();
    }

    private static string StateFile(string jobId) => Path.Combine(AgentConfig.Folder, "sync-state", jobId + ".json");
    private static string RecycleFolder => Path.Combine(AgentConfig.Folder, "Recycle");

    public static async Task<SyncResult> RunAsync(ServerClient client, ResourceConfig res, ProgressTracker tracker, ProgressTracker.Job job,
        Func<string, bool> excluded, Throttle? throttle, Action<int> starting, CancellationToken ct)
    {
        if (res.PcJobId.Length == 0 || !res.PcJobId.All(char.IsAsciiLetterOrDigit)) throw new ServerException("bad job");
        if (SyncNames.WhyNotWritable(res.Path, AgentConfig.Folder) is { } why) throw new IOException($"'{res.Path}' can't be synced: {why}.");
        // What was in step belongs to this pair of folders: another folder on either side starts over (and deletes nothing).
        string revision = res.PcRevision + "|" + res.Path;
        var state = LoadState(res.PcJobId, revision);
        var last = ByPath(state.Files);

        if (!Directory.Exists(res.Path))
        {
            // A folder that held files and is gone (a drive not plugged in) must not read as "everything was deleted".
            if (last.Count > 0) throw new IOException($"'{res.Path}' isn't there; nothing was changed.");
            Directory.CreateDirectory(res.Path);
        }
        string root = Path.TrimEndingDirectorySeparator(new DirectoryInfo(res.Path).FullName);

        var listing = await client.JobFilesAsync(res.PcJobId, ct);
        var (here, hereComplete) = Scan(root, excluded);
        var pc = ByPath(listing.Files.Where(f => SyncNames.IsPortable(f.Path) && !SyncNames.IsInternal(f.Path) && !excluded(f.Path)));
        var plan = SyncPlanner.Plan(res.Type, res.MirrorDeletes, here, hereComplete, pc, listing.Complete, last);

        var union = here.Keys.Union(pc.Keys, StringComparer.OrdinalIgnoreCase).ToList();
        tracker.Update(() =>
        {
            job.State = JobProgress.Sending;
            job.Files = union.Count;
            job.Bytes = union.Sum(p => pc.TryGetValue(p, out var f) ? f.Size : here[p].Size);
            job.FilesToSend = plan.Actions.Count;
            job.BytesToSend = plan.Actions.Sum(a => a.Size);
        });
        AgentLog.Write($"[{res.Name}] {union.Count} files, {plan.Actions.Count} to copy or remove");

        ShowPlan(res.Name, plan, here, pc);
        starting(plan.Actions.Count);

        // Start from what is already equal; each file that works is added, so a failure is simply tried again next time.
        var agreed = new Dictionary<string, JobFile>(last, StringComparer.OrdinalIgnoreCase);
        foreach (var p in plan.Same) agreed[p] = pc[p];
        foreach (var gone in agreed.Keys.Where(p => !here.ContainsKey(p) && !pc.ContainsKey(p)).ToList()) agreed.Remove(gone);

        var copy = new Copying(client, res, root, pc, agreed, throttle);
        int errors = hereComplete ? 0 : 1;
        try
        {
            foreach (var a in plan.Actions)
            {
                await RunMonitor.WaitWhilePausedAsync(ct);
                ct.ThrowIfCancellationRequested();
                tracker.File(a.Path);
                RunMonitor.Copying(res.Name, a.Path, 0);
                long before = job.BytesSent;
                void Done(long n) { tracker.Update(() => job.BytesSent = before + n); RunMonitor.Copying(res.Name, a.Path, n); }
                try
                {
                    string full = Local(root, a.Path);
                    if (a.Step is SyncStep.Download or SyncStep.Conflict) HoldLimit(root, pc[a.Path].Size, res.MaxFillPercent);
                    await ApplyAsync(copy, a, full, here.ContainsKey(a.Path), Done, ct);
                    tracker.Update(() => { job.FilesSent++; job.BytesSent = before + a.Size; });
                    RunMonitor.Finished(res.Name, a.Path, true);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException || ex is ServerException { Status: 400 or 422 })
                {
                    errors++;
                    tracker.Update(() => job.Errors++);
                    RunMonitor.Finished(res.Name, a.Path, false, ex.Message);
                    AgentLog.Write($"[{res.Name}] '{a.Path}': {ex.Message}");
                }
            }
        }
        finally
        {
            Directory.CreateDirectory(Path.GetDirectoryName(StateFile(res.PcJobId))!);
            File.WriteAllText(StateFile(res.PcJobId), JsonSerializer.Serialize(new State { Revision = revision, Files = agreed.Select(kv => kv.Value with { Path = kv.Key }).ToList() }));
        }
        CleanRecycle();
        DateTime? inStepAt = errors == 0 && plan.Warning is null ? await InStepAsync(root, excluded, agreed, ct) : null;
        return new SyncResult(union.Count, copy.Copied, copy.Bytes, errors, copy.Removed, plan.Warning, inStepAt);
    }

    /// <summary>Lists what is about to happen in the run window.</summary>
    private static void ShowPlan(string job, SyncPlan plan, Dictionary<string, JobFile> here, Dictionary<string, JobFile> pc)
    {
        RunMonitor.Plan(job, plan.Actions.Select(a => (a.Path, a.Size,
            pc.TryGetValue(a.Path, out var theirs) ? theirs.MtimeUnixMs : here.TryGetValue(a.Path, out var ours) ? ours.MtimeUnixMs : 0L,
            a.Step switch { SyncStep.Download => "get", SyncStep.Conflict => "conflict", SyncStep.DeleteHere => "delete", SyncStep.DeleteOnPc => "delete-pc", _ => "send" })));
    }

    private static State LoadState(string jobId, string revision)
    {
        State state = new();
        try { state = JsonSerializer.Deserialize<State>(File.ReadAllText(StateFile(jobId))) ?? new(); }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException) { }
        return state.Revision == revision ? state : new State { Revision = revision };
    }

    /// <summary>What the copies of one run share, and what they add up to.</summary>
    private sealed record Copying(ServerClient Client, ResourceConfig Res, string Root, Dictionary<string, JobFile> Pc,
        Dictionary<string, JobFile> Agreed, Throttle? Throttle)
    {
        public int Copied, Removed;
        public long Bytes;
    }

    private static async Task ApplyAsync(Copying copy, SyncAction a, string full, bool existsHere, Action<long> done, CancellationToken ct)
    {
        var (client, res, root, pc, agreed, throttle) = copy;
        switch (a.Step)
        {
            case SyncStep.Download:
                agreed[a.Path] = await DownloadAsync(client, res, pc[a.Path], full, existsHere, done, ct);
                copy.Copied++; copy.Bytes += pc[a.Path].Size;
                break;
            case SyncStep.Upload:
                agreed[a.Path] = await UploadAsync(client, res.PcJobId, a.Path, full, throttle, done, ct);
                copy.Copied++; copy.Bytes += agreed[a.Path].Size;
                break;
            case SyncStep.Conflict:
            {
                // Keep both: ours moves to a name that says so, the PC's takes the original name.
                string other = ConflictName(a.Path, DateTime.Now);
                File.Move(full, Local(root, other));
                var theirs = await DownloadAsync(client, res, pc[a.Path], full, false, done, ct);
                agreed[a.Path] = theirs;
                agreed[other] = await UploadAsync(client, res.PcJobId, other, Local(root, other), throttle, n => done(theirs.Size + n), ct);
                AgentLog.Write($"[{res.Name}] '{a.Path}' changed on both sides; both are kept, one as '{other}'");
                copy.Copied += 2; copy.Bytes += theirs.Size + agreed[other].Size;
                break;
            }
            case SyncStep.DeleteHere:
                Recycle(res.Name, a.Path, full);
                agreed.Remove(a.Path);
                copy.Removed++;
                break;
            case SyncStep.DeleteOnPc:
                await client.JobDeleteAsync(res.PcJobId, a.Path, ct);
                agreed.Remove(a.Path);
                copy.Removed++;
                break;
        }
    }

    /// <summary>
    /// The sync's own writes are noticed as changes too. Looks again: if nothing differs, they are not news, and the
    /// time of that look is returned.
    /// </summary>
    private static async Task<DateTime?> InStepAsync(string root, Func<string, bool> excluded, Dictionary<string, JobFile> agreed, CancellationToken ct)
    {
        await Task.Delay(500, ct);
        var at = DateTime.UtcNow;
        var (after, complete) = Scan(root, excluded);
        return complete && after.All(kv => agreed.TryGetValue(kv.Key, out var a) && SyncPlanner.SameFile(a, kv.Value))
            && agreed.Keys.All(after.ContainsKey) ? at : null;
    }

    /// <summary>A file that would take this drive past the job's storage limit is not fetched.</summary>
    private static void HoldLimit(string root, long size, double limit)
    {
        var (free, total, _) = ExtraTargets.FreeAt(root);
        if (free is { } f && total is { } t && !StorageLimit.Allows(t, f, size, limit))
            throw new IOException(StorageLimit.Refusal("this drive", t, f, size, limit));
    }

    public static string ConflictName(string path, DateTime now)
    {
        int slash = path.LastIndexOf('/');
        string dir = path[..(slash + 1)], name = path[(slash + 1)..], ext = Path.GetExtension(name);
        string machine = new(Environment.MachineName.Where(c => char.IsLetterOrDigit(c) || c is '-' or '_').ToArray());
        return $"{dir}{name[..^ext.Length]} (conflict from {machine} {now:yyyy-MM-dd HHmmss}){ext}";
    }

    private static Dictionary<string, JobFile> ByPath(IEnumerable<JobFile> files)
    {
        var map = new Dictionary<string, JobFile>(StringComparer.OrdinalIgnoreCase);
        foreach (var f in files) map.TryAdd(f.Path, f);
        return map;
    }

    private static (Dictionary<string, JobFile> Files, bool Complete) Scan(string root, Func<string, bool> excluded)
    {
        var map = new Dictionary<string, JobFile>(StringComparer.OrdinalIgnoreCase);
        bool complete = true;
        var stack = new Stack<string>();
        stack.Push(root);
        while (stack.Count > 0)
        {
            List<FileSystemInfo> entries;
            try { entries = new DirectoryInfo(stack.Pop()).EnumerateFileSystemInfos().ToList(); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { complete = false; continue; }
            foreach (var e in entries)
            {
                if (e.LinkTarget is not null) continue;
                string rel = Path.GetRelativePath(root, e.FullName).Replace('\\', '/');
                if (e.Name == SyncNames.PartFolder || SyncNames.IsInternal(rel) || excluded(rel + (e is DirectoryInfo ? "/" : ""))) continue;
                if (e is DirectoryInfo) { stack.Push(e.FullName); continue; }
                if (OperatingSystem.IsWindows() && e.Attributes.HasFlag(FileAttributes.Offline) || !SyncNames.IsPortable(rel)) continue;
                var f = (FileInfo)e;
                map.TryAdd(rel, new JobFile(rel, f.Length, Api.ToUnixMs(f.LastWriteTimeUtc)));
            }
        }
        return (map, complete);
    }

    private static string Local(string root, string relative)
    {
        if (!SyncNames.IsPortable(relative)) throw new IOException("bad file name");
        string current = root;
        foreach (var segment in relative.Split('/'))
        {
            current = Path.Combine(current, segment);
            if (new DirectoryInfo(current).LinkTarget is not null) throw new IOException("links are not followed");
        }
        return current;
    }

    private static async Task<JobFile> DownloadAsync(ServerClient client, ResourceConfig res, JobFile file, string full, bool replacing, Action<long> done, CancellationToken ct)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        string tmp = SafeFiles.TempFor(full, SyncNames.TempSuffix);
        try
        {
            await using (var output = File.Create(tmp)) await client.JobDownloadAsync(res.PcJobId, file.Path, output, ct);
            if (new FileInfo(tmp).Length != file.Size) throw new IOException("the file changed on the PC while copying; it will be copied next time");
            File.SetLastWriteTimeUtc(tmp, Api.FromUnixMs(file.MtimeUnixMs));
            if (replacing && File.Exists(full)) Recycle(res.Name, file.Path, full);
            File.Move(tmp, full);
            done(file.Size);
            return file;
        }
        finally { if (File.Exists(tmp)) File.Delete(tmp); }
    }

    private static async Task<JobFile> UploadAsync(ServerClient client, string jobId, string relative, string full, Throttle? throttle, Action<long> done, CancellationToken ct)
    {
        await using var fs = new FileStream(full, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 16, FileOptions.SequentialScan);
        long size = fs.Length, mtime = Api.ToUnixMs(File.GetLastWriteTimeUtc(full));
        string sha = Convert.ToHexString(await SHA256.HashDataAsync(fs, ct));
        var buffer = new byte[Api.ChunkBytes];
        long offset = 0;
        for (int round = 0; ; round++)
        {
            fs.Seek(offset, SeekOrigin.Begin);
            int n = await fs.ReadAtLeastAsync(buffer, (int)Math.Min(buffer.Length, size - offset), throwOnEndOfStream: false, ct);
            if (n == 0 && offset < size) throw new IOException("the file got shorter while copying");
            if (throttle is not null) await throttle.TakeAsync(n, ct);
            var state = await client.JobUploadAsync(jobId, relative, offset, size, mtime, sha, buffer.AsMemory(0, n), ct);
            if (state.Done) break;
            offset = state.Offset;
            done(offset);
            if (round > size / Api.ChunkBytes + 100) throw new IOException("the PC didn't accept the file");
        }
        done(size);
        return new JobFile(relative, size, mtime);
    }

    private static void Recycle(string job, string relative, string full)
    {
        string safeJob = new(job.Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c).ToArray());
        SafeFiles.Keep(full, RecycleFolder, DateTime.Now.ToString(SafeFiles.StampFormat), safeJob + "/" + relative);
    }

    /// <summary>Replaced and removed files are kept for 30 days.</summary>
    private static void CleanRecycle()
    {
        if (!Directory.Exists(RecycleFolder)) return;
        foreach (var d in Directory.GetDirectories(RecycleFolder))
            if (Directory.GetCreationTime(d) < DateTime.Now.AddDays(-30)) try { Directory.Delete(d, true); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}
