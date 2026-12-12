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
        Func<string, bool> excluded, Throttle? throttle, CancellationToken ct)
    {
        if (res.PcJobId.Length == 0 || !res.PcJobId.All(char.IsAsciiLetterOrDigit)) throw new ServerException("bad job");
        if (SyncNames.WhyNotWritable(res.Path, AgentConfig.Folder) is { } why) throw new IOException($"'{res.Path}' can't be synced: {why}.");
        // What was in step belongs to this pair of folders: another folder on either side starts over (and deletes nothing).
        string revision = res.PcRevision + "|" + res.Path;
        State state = new();
        try { state = JsonSerializer.Deserialize<State>(File.ReadAllText(StateFile(res.PcJobId))) ?? new(); }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException) { }
        if (state.Revision != revision) state = new State { Revision = revision };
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

        // Start from what is already equal; each file that works is added, so a failure is simply tried again next time.
        var agreed = new Dictionary<string, JobFile>(last, StringComparer.OrdinalIgnoreCase);
        foreach (var p in plan.Same) agreed[p] = pc[p];
        foreach (var gone in agreed.Keys.Where(p => !here.ContainsKey(p) && !pc.ContainsKey(p)).ToList()) agreed.Remove(gone);

        int copied = 0, removed = 0, errors = hereComplete ? 0 : 1;
        long bytes = 0;
        try
        {
            foreach (var a in plan.Actions)
            {
                ct.ThrowIfCancellationRequested();
                tracker.File(a.Path);
                long before = job.BytesSent;
                void Done(long n) => tracker.Update(() => job.BytesSent = before + n);
                try
                {
                    string full = Local(root, a.Path);
                    switch (a.Step)
                    {
                        case SyncStep.Download:
                            agreed[a.Path] = await DownloadAsync(client, res, pc[a.Path], full, here.ContainsKey(a.Path), Done, ct);
                            copied++; bytes += pc[a.Path].Size;
                            break;
                        case SyncStep.Upload:
                            agreed[a.Path] = await UploadAsync(client, res.PcJobId, a.Path, full, throttle, Done, ct);
                            copied++; bytes += agreed[a.Path].Size;
                            break;
                        case SyncStep.Conflict:
                        {
                            // Keep both: ours moves to a name that says so, the PC's takes the original name.
                            string other = ConflictName(a.Path, DateTime.Now);
                            File.Move(full, Local(root, other));
                            var theirs = await DownloadAsync(client, res, pc[a.Path], full, false, Done, ct);
                            agreed[a.Path] = theirs;
                            agreed[other] = await UploadAsync(client, res.PcJobId, other, Local(root, other), throttle, n => Done(theirs.Size + n), ct);
                            AgentLog.Write($"[{res.Name}] '{a.Path}' changed on both sides; both are kept, one as '{other}'");
                            copied += 2; bytes += theirs.Size + agreed[other].Size;
                            break;
                        }
                        case SyncStep.DeleteHere:
                            Recycle(res.Name, a.Path, full);
                            agreed.Remove(a.Path);
                            removed++;
                            break;
                        case SyncStep.DeleteOnPc:
                            await client.JobDeleteAsync(res.PcJobId, a.Path, ct);
                            agreed.Remove(a.Path);
                            removed++;
                            break;
                    }
                    tracker.Update(() => { job.FilesSent++; job.BytesSent = before + a.Size; });
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException || ex is ServerException { Status: 400 or 422 })
                {
                    errors++;
                    tracker.Update(() => job.Errors++);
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
        // The sync's own writes are noticed as changes too. Look again: if nothing differs, they are not news.
        DateTime? inStepAt = null;
        if (errors == 0 && plan.Warning is null)
        {
            await Task.Delay(500, ct);
            var at = DateTime.UtcNow;
            var (after, complete) = Scan(root, excluded);
            if (complete && after.All(kv => agreed.TryGetValue(kv.Key, out var a) && SyncPlanner.SameFile(a, kv.Value))
                && agreed.Keys.All(after.ContainsKey)) inStepAt = at;
        }
        return new SyncResult(union.Count, copied, bytes, errors, removed, plan.Warning, inStepAt);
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
        string tmp = full + SyncNames.TempSuffix;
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
        string kept = Path.Combine(RecycleFolder, DateTime.Now.ToString("yyyy-MM-dd_HHmmss"), safeJob, relative.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(kept)!);
        File.Move(full, kept, overwrite: true);
    }

    /// <summary>Replaced and removed files are kept for 30 days.</summary>
    private static void CleanRecycle()
    {
        if (!Directory.Exists(RecycleFolder)) return;
        foreach (var d in Directory.GetDirectories(RecycleFolder))
            if (Directory.GetCreationTime(d) < DateTime.Now.AddDays(-30)) try { Directory.Delete(d, true); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}
