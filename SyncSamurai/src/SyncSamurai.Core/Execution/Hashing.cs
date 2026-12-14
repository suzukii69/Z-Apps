using System.Security.Cryptography;

namespace SyncSamurai.Core.Execution;

public static class Hashing
{
    public static byte[] Sha256(string path, CancellationToken ct = default)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete,
            bufferSize: 1 << 20, FileOptions.SequentialScan);
        return Sha256(fs, ct);
    }

    public static byte[] Sha256(Stream stream, CancellationToken ct = default)
    {
        var fs = stream;
        using var sha = SHA256.Create();
        var buffer = new byte[1 << 20];
        int read;
        while ((read = fs.Read(buffer, 0, buffer.Length)) > 0)
        {
            ct.ThrowIfCancellationRequested();
            sha.TransformBlock(buffer, 0, read, null, 0);
        }
        sha.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
        return sha.Hash!;
    }

    /// <summary>Compares two files byte by byte, stopping at the first difference.</summary>
    public static bool SameBytes(string a, string b, CancellationToken ct = default)
    {
        using var x = new FileStream(a, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20, FileOptions.SequentialScan);
        using var y = new FileStream(b, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20, FileOptions.SequentialScan);
        if (x.Length != y.Length) return false;
        var p = new byte[1 << 20];
        var q = new byte[1 << 20];
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            int n = x.ReadAtLeast(p, p.Length, throwOnEndOfStream: false);
            int m = y.ReadAtLeast(q, q.Length, throwOnEndOfStream: false);
            if (n != m || !p.AsSpan(0, n).SequenceEqual(q.AsSpan(0, m))) return false;
            if (n == 0) return true;
        }
    }

    public static bool SameContent(string a, string b, CancellationToken ct = default)
    {
        if (new FileInfo(a).Length != new FileInfo(b).Length) return false;
        return Sha256(a, ct).AsSpan().SequenceEqual(Sha256(b, ct));
    }
}
