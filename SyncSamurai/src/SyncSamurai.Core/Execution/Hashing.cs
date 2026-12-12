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

    public static bool SameContent(string a, string b, CancellationToken ct = default)
    {
        if (new FileInfo(a).Length != new FileInfo(b).Length) return false;
        return Sha256(a, ct).AsSpan().SequenceEqual(Sha256(b, ct));
    }
}
