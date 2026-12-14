using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using SyncSamurai.Core.Execution;
using SyncSamurai.Protocol;

namespace SyncSamurai.Receiver;

public sealed class ReceiverException(int status, string message) : Exception(message)
{
    public int Status { get; } = status;
}

/// <summary>
/// One device's backup: &lt;BackupRoot&gt;\&lt;Device&gt;\&lt;Resource&gt;\... plus "_ssync" with the index (original path →
/// stored path, size, time, hash), half-finished uploads, replaced versions (History) and removed files (Recycle).
/// Nothing is ever deleted outright: old versions and files gone from the device are moved aside and kept KeepDays.
/// </summary>
public sealed class DeviceStore
{
    private readonly string _root;
    private readonly string _data;
    private readonly string _db;
    private readonly SemaphoreSlim _gate = new(1, 1);

    public DeviceStore(string backupRoot, DeviceRecord device)
    {
        _root = Path.Combine(backupRoot, device.Folder);
        _data = Path.Combine(_root, "_ssync");
        _db = Path.Combine(_data, "index.db");
        Prepare();
    }

    /// <summary>Makes the folders and the index. Also needed later, if someone deletes this device's folder while the
    /// receiver is running.</summary>
    private void Prepare()
    {
        Directory.CreateDirectory(Path.Combine(_data, "uploads"));
        using var c = Connect();
        Exec(c, """
            CREATE TABLE IF NOT EXISTS files(
              resource TEXT NOT NULL, path TEXT NOT NULL, stored TEXT NOT NULL,
              size INTEGER NOT NULL, mtime INTEGER NOT NULL, sha256 TEXT NOT NULL, updated INTEGER NOT NULL,
              PRIMARY KEY(resource, path));
            CREATE UNIQUE INDEX IF NOT EXISTS files_stored ON files(stored COLLATE NOCASE);
            """);
    }

    public string Root => _root;

    private SqliteConnection Open()
    {
        if (!File.Exists(_db) || !Directory.Exists(Path.Combine(_data, "uploads"))) Prepare();
        return Connect();
    }

    private SqliteConnection Connect()
    {
        var c = new SqliteConnection($"Data Source={_db};Pooling=False");
        c.Open();
        Exec(c, "PRAGMA journal_mode=WAL; PRAGMA busy_timeout=5000;");
        return c;
    }

    private static void Exec(SqliteConnection c, string sql, params (string, object)[] args)
    {
        using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        foreach (var (n, v) in args) cmd.Parameters.AddWithValue(n, v);
        cmd.ExecuteNonQuery();
    }

    // ---------- manifest ----------

    /// <summary>The files the receiver doesn't have yet, has in an older version, or no longer finds in the backup folder
    /// (deleted or changed there since they arrived), so the device sends them again.</summary>
    public List<string> Needed(string resource, IEnumerable<FileItem> files)
    {
        var known = Index(resource).ToDictionary(f => f.Path, StringComparer.Ordinal);
        var stored = StoredPaths(resource);
        var needed = new List<string>();
        foreach (var f in files)
        {
            if (!Api.IsSafeRelativePath(f.Path)) continue;
            if (!known.TryGetValue(f.Path, out var k) || k.Size != f.Size || Math.Abs(k.MtimeUnixMs - f.MtimeUnixMs) > 2000
                || !StillThere(stored[f.Path], k.Size))
                needed.Add(f.Path);
        }
        return needed;
    }

    private bool StillThere(string stored, long size)
    {
        var file = new FileInfo(Path.Combine(_root, stored));
        return file.Exists && file.Length == size;
    }

    private Dictionary<string, string> StoredPaths(string resource)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT path, stored FROM files WHERE resource=$r";
        cmd.Parameters.AddWithValue("$r", resource);
        using var r = cmd.ExecuteReader();
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        while (r.Read()) map[r.GetString(0)] = r.GetString(1);
        return map;
    }

    public List<RemoteFile> Index(string resource)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT path, size, mtime, sha256 FROM files WHERE resource=$r ORDER BY path";
        cmd.Parameters.AddWithValue("$r", resource);
        using var r = cmd.ExecuteReader();
        var list = new List<RemoteFile>();
        while (r.Read()) list.Add(new RemoteFile(r.GetString(0), r.GetInt64(1), r.GetInt64(2), r.GetString(3)));
        return list;
    }

    public List<string> Resources()
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT DISTINCT resource FROM files ORDER BY resource";
        using var r = cmd.ExecuteReader();
        var list = new List<string>();
        while (r.Read()) list.Add(r.GetString(0));
        return list;
    }

    private string? StoredPathOf(SqliteConnection c, string resource, string path)
    {
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT stored FROM files WHERE resource=$r AND path=$p";
        cmd.Parameters.AddWithValue("$r", resource);
        cmd.Parameters.AddWithValue("$p", path);
        return cmd.ExecuteScalar() as string;
    }

    /// <summary>Where a file is (or will be) stored, relative to the device folder. Avoids clashes such as
    /// "Photo.jpg" and "photo.jpg", which a phone or Linux can hold side by side but Windows can't.</summary>
    private string Allocate(SqliteConnection c, string resource, string path)
    {
        if (StoredPathOf(c, resource, path) is { } existing) return existing;
        string baseStored = Path.Combine(PathMapper.SafeSegment(resource), PathMapper.ToStored(path));
        string candidate = baseStored;
        for (int i = 2; ; i++)
        {
            using var cmd = c.CreateCommand();
            cmd.CommandText = "SELECT 1 FROM files WHERE stored=$s COLLATE NOCASE";
            cmd.Parameters.AddWithValue("$s", candidate);
            if (cmd.ExecuteScalar() is null && !File.Exists(Path.Combine(_root, candidate))) return candidate;
            string dir = Path.GetDirectoryName(baseStored)!, name = Path.GetFileNameWithoutExtension(baseStored), ext = Path.GetExtension(baseStored);
            candidate = Path.Combine(dir, $"{name} ({i}){ext}");
        }
    }

    // ---------- uploads ----------

    private sealed record UploadMeta(string Resource, string Path, long Size, long MtimeUnixMs, string Sha256);

    private static readonly ConcurrentDictionary<string, object> PartLocks = new();

    private string PartFile(string id) => Path.Combine(_data, "uploads", id + ".part");
    private string MetaFile(string id) => Path.Combine(_data, "uploads", id + ".json");

    /// <summary>Starts an upload, or resumes one that was cut off (same file, same version).</summary>
    public UploadState StartUpload(UploadStart s, double maxFill = StorageLimit.Default)
    {
        if (!Api.IsSafeRelativePath(s.Path) || s.Size < 0 || s.Sha256.Length != 64) throw new ReceiverException(400, "bad upload request");
        if (FreeSpace.Available(_root) is { } free && free < s.Size + 256L * 1024 * 1024)
            throw new ReceiverException(507, "the backup drive on the PC is full");
        if (FreeSpace.Volume(_root) is { } v && !StorageLimit.Allows(v.Total, v.Free, s.Size, maxFill))
            throw new ReceiverException(507, StorageLimit.Refusal("the backup drive on the PC", v.Total, v.Free, s.Size, maxFill));
        string id = Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(
            $"{s.Resource}\n{s.Path}\n{s.Size}\n{s.MtimeUnixMs}\n{s.Sha256.ToUpperInvariant()}")))[..32];
        lock (PartLocks.GetOrAdd(id, _ => new object()))
        {
            File.WriteAllText(MetaFile(id), JsonSerializer.Serialize(new UploadMeta(s.Resource, s.Path, s.Size, s.MtimeUnixMs, s.Sha256.ToUpperInvariant())));
            long have = File.Exists(PartFile(id)) ? new FileInfo(PartFile(id)).Length : 0;
            if (have > s.Size) { File.Delete(PartFile(id)); have = 0; }
            if (have == s.Size) return Complete(id);
            return new UploadState(id, have, false);
        }
    }

    /// <summary>Appends bytes at <paramref name="offset"/>; finishes the file when the last byte arrives.</summary>
    public async Task<UploadState> AppendAsync(string id, long offset, Stream body, CancellationToken ct)
    {
        if (id.Length != 32 || !id.All(Uri.IsHexDigit) || !File.Exists(MetaFile(id))) throw new ReceiverException(404, "unknown upload");
        var meta = JsonSerializer.Deserialize<UploadMeta>(File.ReadAllText(MetaFile(id)))!;
        await using (var fs = new FileStream(PartFile(id), FileMode.OpenOrCreate, FileAccess.Write, FileShare.None))
        {
            if (fs.Length != offset) return new UploadState(id, fs.Length, false); // agent resends from where we are
            fs.Seek(offset, SeekOrigin.Begin);
            var buffer = new byte[81920];
            long written = 0;
            int n;
            while ((n = await body.ReadAsync(buffer, ct)) > 0)
            {
                if (offset + written + n > meta.Size) throw new ReceiverException(400, "more data than the file's size");
                await fs.WriteAsync(buffer.AsMemory(0, n), ct);
                written += n;
            }
        }
        long now = offset + (new FileInfo(PartFile(id)).Length - offset);
        return now == meta.Size ? Complete(id) : new UploadState(id, now, false);
    }

    private UploadState Complete(string id)
    {
        var meta = JsonSerializer.Deserialize<UploadMeta>(File.ReadAllText(MetaFile(id)))!;
        string part = PartFile(id);
        string hash;
        using (var fs = File.OpenRead(part)) hash = Convert.ToHexString(SHA256.HashData(fs));
        if (hash != meta.Sha256)
        {
            File.Delete(part);
            throw new ReceiverException(422, $"'{meta.Path}' arrived damaged (checksum mismatch); it will be sent again");
        }

        _gate.Wait();
        try
        {
            using var c = Open();
            string stored = Allocate(c, meta.Resource, meta.Path);
            string full = Path.Combine(_root, stored);
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            File.SetLastWriteTimeUtc(part, Api.FromUnixMs(meta.MtimeUnixMs));
            if (File.Exists(full)) MoveAside("History", stored);
            // Index first, file second: if the PC stops in between, the file is missing and the device sends it again,
            // to the same place. The other order could leave an unlisted file behind.
            Exec(c, """
                INSERT INTO files(resource, path, stored, size, mtime, sha256, updated) VALUES($r,$p,$s,$z,$m,$h,$u)
                ON CONFLICT(resource, path) DO UPDATE SET stored=$s, size=$z, mtime=$m, sha256=$h, updated=$u
                """, ("$r", meta.Resource), ("$p", meta.Path), ("$s", stored), ("$z", meta.Size), ("$m", meta.MtimeUnixMs),
                ("$h", meta.Sha256), ("$u", Api.ToUnixMs(DateTime.UtcNow)));
            File.Move(part, full);
        }
        finally { _gate.Release(); }
        File.Delete(MetaFile(id));
        PartLocks.TryRemove(id, out _);
        return new UploadState(id, meta.Size, true);
    }

    // ---------- deletions ----------

    /// <summary>
    /// Moves files that are no longer on the device to Recycle. Refuses when it looks like a mistake
    /// (the device suddenly reports nothing, or more than half of a sizable backup), and says why.
    /// </summary>
    public (int Recycled, string? Warning) MirrorDeletes(string resource, IReadOnlySet<string> present)
    {
        var gone = Index(resource).Where(f => !present.Contains(f.Path)).ToList();
        if (gone.Count == 0) return (0, null);
        int total = Index(resource).Count;
        if (present.Count == 0)
            return (0, $"'{resource}' reported no files at all, so nothing was removed from the backup (the app may have lost access to it).");
        if (total >= 20 && gone.Count * 2 > total)
            return (0, $"{gone.Count} of {total} files in '{resource}' disappeared from the device; the backup kept them. " +
                       "If that's intended, remove them on the PC.");

        _gate.Wait();
        try
        {
            using var c = Open();
            foreach (var f in gone)
            {
                if (StoredPathOf(c, resource, f.Path) is { } stored)
                {
                    if (File.Exists(Path.Combine(_root, stored))) MoveAside("Recycle", stored);
                    Exec(c, "DELETE FROM files WHERE resource=$r AND path=$p", ("$r", resource), ("$p", f.Path));
                }
            }
        }
        finally { _gate.Release(); }
        return (gone.Count, null);
    }

    private void MoveAside(string bin, string stored)
    {
        SafeFiles.Keep(Path.Combine(_root, stored), Path.Combine(_data, bin), DateTime.Now.ToString(SafeFiles.StampFormat), stored);
    }

    /// <summary>Removes History/Recycle entries older than <paramref name="keepDays"/> days, and stale half-uploads.</summary>
    public void Cleanup(int keepDays)
    {
        if (keepDays > 0)
        {
            var cutoff = DateTime.Now.AddDays(-keepDays);
            foreach (var bin in new[] { "History", "Recycle" })
            {
                string dir = Path.Combine(_data, bin);
                if (!Directory.Exists(dir)) continue;
                foreach (var d in Directory.GetDirectories(dir))
                    if (Directory.GetCreationTime(d) < cutoff) try { Directory.Delete(d, true); } catch { }
            }
        }
        foreach (var f in Directory.GetFiles(Path.Combine(_data, "uploads")))
            if (File.GetLastWriteTime(f) < DateTime.Now.AddDays(-7)) try { File.Delete(f); } catch { }
    }

    // ---------- restore ----------

    public (string FullPath, RemoteFile Info)? Find(string resource, string path)
    {
        using var c = Open();
        if (StoredPathOf(c, resource, path) is not { } stored) return null;
        var info = Index(resource).First(f => f.Path == path);
        string full = Path.Combine(_root, stored);
        return File.Exists(full) ? (full, info) : null;
    }
}
