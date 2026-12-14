using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;

namespace SyncSamurai.Protocol;

/// <summary>Who holds a folder that somebody else asked for.</summary>
public sealed record FolderInUse(string Owner, string Folder, string OwnerId);

/// <summary>
/// Keeps two runs off the same folder, across every SyncSamurai process that shares a lock folder (app, background
/// service, command line, receiver; on a device: the agent). Folders clash when they are the same or one is inside the
/// other. Claims of one owner never clash with each other.
///
/// A claim is a small file held open for as long as the run lasts; Windows deletes it when the process ends, and a
/// left-over one (power cut) is recognised because nothing holds it.
/// </summary>
public sealed class FolderClaim : IDisposable
{
    private sealed record Content(string OwnerId, string Owner, List<string> Folders);

    private readonly FileStream _file;

    private FolderClaim(FileStream file) => _file = file;

    public void Dispose() => _file.Dispose();

    /// <summary>Claims all of <paramref name="folders"/> at once, or none of them and says who is in the way.</summary>
    public static FolderClaim? TryAcquire(string lockDir, string ownerId, string owner, IEnumerable<string> folders, out FolderInUse? inUse)
    {
        inUse = null;
        var mine = folders.Where(f => !string.IsNullOrWhiteSpace(f)).Select(Normalize).ToList();
        Directory.CreateDirectory(lockDir);
        using var gate = OpenGate(lockDir);
        foreach (var other in Live(lockDir))
        {
            if (other.OwnerId == ownerId) continue;
            foreach (var theirs in other.Folders)
                if (mine.Any(m => Overlaps(m, theirs)))
                {
                    inUse = new FolderInUse(other.Owner, theirs.Length > 3 ? theirs.TrimEnd(Path.DirectorySeparatorChar) : theirs, other.OwnerId);
                    return null;
                }
        }
        var file = new FileStream(Path.Combine(lockDir, Guid.NewGuid().ToString("N") + ".claim"), FileMode.CreateNew,
            FileAccess.ReadWrite, FileShare.Read, 4096, FileOptions.DeleteOnClose);
        file.Write(JsonSerializer.SerializeToUtf8Bytes(new Content(ownerId, owner, mine)));
        file.Flush();
        return new FolderClaim(file);
    }

    /// <summary>True when two normalized folders are the same, or one is inside the other.</summary>
    private static bool Overlaps(string a, string b)
    {
        var how = OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
        return a.StartsWith(b, how) || b.StartsWith(a, how);
    }

    /// <summary>The folder's real location (mapped drives and junctions followed) with a closing separator.</summary>
    public static string Normalize(string folder)
    {
        string full = Path.GetFullPath(folder);
        if (OperatingSystem.IsWindows()) full = RealPath(full);
        return full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
    }

    /// <summary>Only one process at a time may look at the claims and add one.</summary>
    private static FileStream OpenGate(string lockDir)
    {
        string gate = Path.Combine(lockDir, "folders.gate");
        for (int attempt = 0; ; attempt++)
        {
            try { return new FileStream(gate, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
            catch (IOException) when (attempt < 500) { Thread.Sleep(10); }
        }
    }

    private static IEnumerable<Content> Live(string lockDir)
    {
        foreach (var path in Directory.GetFiles(lockDir, "*.claim"))
        {
            try
            {
                using (new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) { }
                File.Delete(path); // nothing holds it: left behind by a process that died
                continue;
            }
            catch (FileNotFoundException) { continue; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* held: a live claim */ }

            Content? content = null;
            try
            {
                using var read = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                content = JsonSerializer.Deserialize<Content>(read);
            }
            catch (FileNotFoundException) { /* released just now */ }
            if (content is not null) yield return content;
        }
    }

    // ---------- where a folder really is ----------

    private static string RealPath(string full)
    {
        // The folder may not exist yet: resolve the part that does and keep the rest.
        string existing = full, rest = "";
        // An offline NAS takes seconds to say no, so when the whole drive or share is missing, stop at that one question.
        if (Path.GetPathRoot(full) is { Length: > 0 } root && !Directory.Exists(root)) return full;
        while (!Directory.Exists(existing))
        {
            string? parent = Path.GetDirectoryName(existing);
            if (parent is null) return full;
            rest = Path.Combine(Path.GetFileName(existing), rest);
            existing = parent;
        }
        using var handle = CreateFile(existing, 0, 7 /* share all */, IntPtr.Zero, 3 /* open */, 0x02000000 /* folder */, IntPtr.Zero);
        if (handle.IsInvalid) return full;
        var buffer = new StringBuilder(1024);
        uint length = GetFinalPathNameByHandle(handle, buffer, (uint)buffer.Capacity, 0);
        if (length == 0 || length >= buffer.Capacity) return full;
        string real = buffer.ToString();
        if (real.StartsWith(@"\\?\UNC\", StringComparison.Ordinal)) real = @"\\" + real[8..];
        else if (real.StartsWith(@"\\?\", StringComparison.Ordinal)) real = real[4..];
        return Path.Combine(real, rest);
    }

    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFile(string name, uint access, uint share, IntPtr security, uint disposition, uint flags, IntPtr template);

    [DllImport("kernel32.dll", EntryPoint = "GetFinalPathNameByHandleW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetFinalPathNameByHandle(SafeFileHandle file, StringBuilder path, uint size, uint flags);
}
