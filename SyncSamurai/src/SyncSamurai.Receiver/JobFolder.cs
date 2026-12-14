using System.Security.Cryptography;
using SyncSamurai.Core;
using SyncSamurai.Protocol;

namespace SyncSamurai.Receiver;

/// <summary>A job the user set up in the app for a paired computer (kept with the device in receiver.json).</summary>
public sealed class PcJobRecord
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = "";
    public string Type { get; set; } = PcJob.Backup;
    public string DevicePath { get; set; } = "";
    /// <summary>The folder on this PC (not used by backup jobs, which go to the device's backup folder).</summary>
    public string PcPath { get; set; } = "";
    public bool MirrorDeletes { get; set; } = true;

    public PcJob ForDevice() => new(Id, Name, Type, DevicePath, MirrorDeletes,
        Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes($"{Type}\n{DevicePath}\n{PcPath}")))[..16]);

    /// <summary>Why this job can't be saved, or null.</summary>
    public string? Problem(IEnumerable<PcJobRecord> others, AppPaths paths)
    {
        Name = Name.Trim();
        DevicePath = DevicePath.Trim().Trim('"');
        PcPath = PcPath.Trim().Trim('"');
        if (Name.Length is 0 or > 100 || Name.IndexOfAny(['/', '\\']) >= 0 || Name is "." or ".." or "_ssync")
            return "Give the job a name without / or \\.";
        if (!PcJob.IsType(Type)) return "Choose the kind of job.";
        if (others.Any(o => o.Id != Id && o.Name.Equals(Name, StringComparison.OrdinalIgnoreCase))) return "This device already has a job with that name.";
        // The device may run another system, so only the shape of its path can be checked here.
        bool windows = DevicePath.Length >= 3 && char.IsLetter(DevicePath[0]) && DevicePath[1] == ':' && DevicePath[2] is '\\' or '/';
        if (!windows && !DevicePath.StartsWith('/'))
            return "Type the folder on the device as a full path, such as C:\\Users\\Ann\\Documents or /home/ann/Documents.";
        if (Type == PcJob.Backup) { PcPath = ""; return null; }
        if (windows ? DevicePath.Length == 3 : DevicePath == "/") return "On the device, pick a folder rather than a whole drive: this kind of job changes files there.";
        return SyncNames.WhyNotWritable(PcPath, paths.DataDir, ReceiverConfig.Load(paths).BackupRoot) is { } why ? $"The folder on this PC can't be used: {why}." : null;
    }
}

/// <summary>
/// The PC folder of one PC-to-device or two-way job, as its device may use it: list, read, add, replace and remove files
/// inside that folder only. Replaced and removed files are kept in the device's Recycle.
/// </summary>
public sealed class JobFolder(string root, string recycle)
{
    private readonly string _root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));

    public bool Exists => Directory.Exists(_root);

    public JobListing List()
    {
        var files = new List<JobFile>();
        bool complete = true;
        var stack = new Stack<string>();
        stack.Push(new DirectoryInfo(_root).FullName);
        while (stack.Count > 0)
        {
            List<FileSystemInfo> entries;
            try { entries = new DirectoryInfo(stack.Pop()).EnumerateFileSystemInfos().ToList(); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { complete = false; continue; }
            foreach (var e in entries)
            {
                if (e.LinkTarget is not null) continue;
                string rel = Path.GetRelativePath(_root, e.FullName).Replace('\\', '/');
                if (SyncNames.IsInternal(rel) || e.Name == SyncNames.PartFolder) continue;
                if (e is DirectoryInfo) { stack.Push(e.FullName); continue; }
                if (e.Attributes.HasFlag(FileAttributes.Offline) || !SyncNames.IsPortable(rel)) continue;
                var f = (FileInfo)e;
                files.Add(new JobFile(rel, f.Length, Api.ToUnixMs(f.LastWriteTimeUtc)));
            }
        }
        return new JobListing(files, complete);
    }

    /// <summary>The full path of a file the device named; it can't lead out of the folder, also not through a link.</summary>
    public string Resolve(string relative)
    {
        if (!SyncNames.IsPortable(relative) || SyncNames.IsInternal(relative)) throw new ReceiverException(400, "bad file name");
        if (!Exists) throw new ReceiverException(404, "the job's folder on the PC is missing");
        string current = _root;
        foreach (var segment in relative.Split('/'))
        {
            current = Path.Combine(current, segment);
            var info = new FileInfo(current);
            if ((info.Exists || Directory.Exists(current)) && info.Attributes.HasFlag(FileAttributes.ReparsePoint) && new DirectoryInfo(current).LinkTarget is not null)
                throw new ReceiverException(400, "links are not followed");
        }
        return current;
    }

    /// <summary>Adds a chunk of an incoming file; the last one is checked and put in place.</summary>
    public async Task<UploadState> ReceiveAsync(string relative, long offset, long size, long mtimeMs, string sha256, Stream body, CancellationToken ct,
        double maxFill = StorageLimit.Default)
    {
        string target = Resolve(relative);
        if (size < 0 || sha256.Length != 64 || !sha256.All(char.IsAsciiHexDigit)) throw new ReceiverException(400, "bad upload");
        string partDir = Path.Combine(_root, SyncNames.PartFolder);
        Directory.CreateDirectory(partDir).Attributes |= FileAttributes.Hidden;
        string part = Path.Combine(partDir, sha256.ToUpperInvariant() + "-" + size);
        long have = File.Exists(part) ? new FileInfo(part).Length : 0;
        if (offset != have) return new UploadState(relative, have, false);
        if (Core.Execution.FreeSpace.Volume(_root) is { } v && !StorageLimit.Allows(v.Total, v.Free, size - have, maxFill))
            throw new ReceiverException(507, StorageLimit.Refusal("the drive on the PC", v.Total, v.Free, size - have, maxFill));
        await using (var output = new FileStream(part, FileMode.Append, FileAccess.Write))
        {
            var buffer = new byte[1 << 16];
            int n;
            while ((n = await body.ReadAsync(buffer, ct)) > 0)
            {
                if (output.Length + n > size) throw new ReceiverException(422, "more data than the file's size");
                await output.WriteAsync(buffer.AsMemory(0, n), ct);
            }
        }
        long now = new FileInfo(part).Length;
        if (now < size) return new UploadState(relative, now, false);
        string actual;
        await using (var check = File.OpenRead(part)) actual = Convert.ToHexString(await SHA256.HashDataAsync(check, ct));
        if (!actual.Equals(sha256, StringComparison.OrdinalIgnoreCase)) { File.Delete(part); throw new ReceiverException(422, "the file arrived damaged"); }
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        if (File.Exists(target)) Keep(target, relative);
        File.Move(part, target);
        File.SetLastWriteTimeUtc(target, Api.FromUnixMs(mtimeMs));
        try { Directory.Delete(partDir); } catch (IOException) { /* other files still arriving */ }
        return new UploadState(relative, now, true);
    }

    public void Remove(string relative)
    {
        string target = Resolve(relative);
        if (File.Exists(target)) Keep(target, relative);
    }

    private void Keep(string file, string relative)
    {
        SafeFiles.Keep(file, recycle, DateTime.Now.ToString(SafeFiles.StampFormat), relative);
    }
}
