using System.Buffers.Binary;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace SyncSamurai.Core.Vault;

/// <summary>
/// The ".ssv" file format used on the backup side of a vault job. One .ssv file per original file.
///
/// Layout:  "SSV1" | flags (1 byte: 1 = compressed, 2 = encrypted) | original size (int64) |
///          original modified time (int64 UTC ticks) | [encrypted: 16-byte file salt, 8-byte nonce prefix] | body
///
/// Body:    the original bytes, Brotli-compressed if flagged, then (if encrypted) cut into 1 MiB chunks,
///          each sealed with AES-256-GCM: [int32 length][ciphertext][16-byte tag]. The chunk number and a
///          "last chunk" flag are part of each chunk's authenticated data, so chunks can't be reordered,
///          dropped or cut off without the reader noticing. Each file gets its own key, derived with HKDF
///          from the vault key and the file's random salt.
/// </summary>
public static class VaultFile
{
    public const string Extension = ".ssv";
    private static readonly byte[] Magic = "SSV1"u8.ToArray();
    private const byte FlagCompressed = 1, FlagEncrypted = 2;
    internal const int ChunkSize = 1 << 20;
    private const int HeaderPlain = 4 + 1 + 8 + 8;

    public sealed record Header(bool Compressed, bool Encrypted, long OriginalSize, long OriginalMtimeTicks);

    /// <summary>Writes <paramref name="source"/> as a vault file. <paramref name="key"/> is required when encrypting.</summary>
    public static void Write(Stream source, Stream output, long originalSize, long mtimeTicks, bool compress, byte[]? key,
        CancellationToken ct = default)
    {
        bool encrypt = key is not null;
        var header = new byte[HeaderPlain + (encrypt ? 24 : 0)];
        Magic.CopyTo(header, 0);
        header[4] = (byte)((compress ? FlagCompressed : 0) | (encrypt ? FlagEncrypted : 0));
        BinaryPrimitives.WriteInt64LittleEndian(header.AsSpan(5), originalSize);
        BinaryPrimitives.WriteInt64LittleEndian(header.AsSpan(13), mtimeTicks);
        if (encrypt) RandomNumberGenerator.Fill(header.AsSpan(HeaderPlain, 24));
        output.Write(header);

        Stream sink = encrypt
            ? new ChunkSealStream(output, FileKey(key!, header.AsSpan(HeaderPlain, 16)), header.AsSpan(HeaderPlain + 16, 8).ToArray(), header)
            : new NonClosing(output);
        using (sink)
        {
            if (compress)
            {
                using var brotli = new BrotliStream(sink, CompressionLevel.Optimal, leaveOpen: true);
                CopyTo(source, brotli, ct);
            }
            else CopyTo(source, sink, ct);
        }
    }

    /// <summary>Opens a vault file for reading the original bytes. Throws <see cref="VaultException"/> if it was altered or the key is wrong.</summary>
    public static Stream OpenRead(Stream input, byte[]? key, out Header header)
    {
        var fixedPart = new byte[HeaderPlain];
        input.ReadExactly(fixedPart);
        if (!fixedPart.AsSpan(0, 4).SequenceEqual(Magic)) throw new VaultException("not a SyncSamurai Pro vault file");
        bool compressed = (fixedPart[4] & FlagCompressed) != 0, encrypted = (fixedPart[4] & FlagEncrypted) != 0;
        header = new Header(compressed, encrypted,
            BinaryPrimitives.ReadInt64LittleEndian(fixedPart.AsSpan(5)), BinaryPrimitives.ReadInt64LittleEndian(fixedPart.AsSpan(13)));

        Stream body = input;
        if (encrypted)
        {
            if (key is null) throw new VaultException("this file is encrypted; the vault password is needed");
            var extra = new byte[24];
            input.ReadExactly(extra);
            byte[] fullHeader = [.. fixedPart, .. extra];
            body = new ChunkOpenStream(input, FileKey(key, extra.AsSpan(0, 16)), extra.AsSpan(16, 8).ToArray(), fullHeader);
        }
        return compressed ? new BrotliStream(body, CompressionMode.Decompress) : body;
    }

    /// <summary>Reads only the plain part of the header (works without the password).</summary>
    public static Header ReadHeader(string path)
    {
        using var fs = File.OpenRead(path);
        var b = new byte[HeaderPlain];
        fs.ReadExactly(b);
        if (!b.AsSpan(0, 4).SequenceEqual(Magic)) throw new VaultException("not a SyncSamurai Pro vault file");
        return new Header((b[4] & FlagCompressed) != 0, (b[4] & FlagEncrypted) != 0,
            BinaryPrimitives.ReadInt64LittleEndian(b.AsSpan(5)), BinaryPrimitives.ReadInt64LittleEndian(b.AsSpan(13)));
    }

    /// <summary>
    /// Restores one vault file to <paramref name="dest"/>. An existing file there is replaced only after the whole
    /// file has been decoded and its size checked; a wrong key or a damaged vault file leaves it as it was.
    /// </summary>
    public static void RestoreTo(string vaultFile, string dest, byte[]? key)
    {
        string tmp = SyncSamurai.Protocol.SafeFiles.TempFor(dest, SyncSamurai.Core.Scanning.PathFilter.TempSuffix);
        try
        {
            using (var input = File.OpenRead(vaultFile))
            using (var plain = OpenRead(input, key, out var header))
            {
                using (var output = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write))
                {
                    plain.CopyTo(output);
                    if (output.Length != header.OriginalSize) throw new VaultException("restored size doesn't match");
                }
                File.SetLastWriteTimeUtc(tmp, new DateTime(header.OriginalMtimeTicks, DateTimeKind.Utc));
            }
            File.Move(tmp, dest, overwrite: true);
        }
        finally { if (File.Exists(tmp)) File.Delete(tmp); }
    }

    // ---------- vault key ----------

    public const string KeyFileName = "vault.json";
    private const int Iterations = 600_000;

    private sealed record KeyFile(int Version, string Salt, int Iterations, string Check);

    /// <summary>
    /// Derives the vault key from the password. The first time, a key file (salt + a check value, never the password)
    /// is written into the vault's data folder; later runs use it to reject a wrong password before writing anything.
    /// </summary>
    public static byte[] UnlockOrCreate(string dataFolder, string password)
    {
        if (string.IsNullOrEmpty(password)) throw new VaultException("the vault needs a password");
        string file = Path.Combine(dataFolder, KeyFileName);
        if (File.Exists(file))
        {
            var kf = JsonSerializer.Deserialize<KeyFile>(File.ReadAllText(file)) ?? throw new VaultException("vault key file is damaged");
            byte[] key = Derive(password, Convert.FromBase64String(kf.Salt), kf.Iterations);
            if (!CryptographicOperations.FixedTimeEquals(Check(key), Convert.FromBase64String(kf.Check)))
                throw new VaultException("wrong vault password");
            return key;
        }

        if (HoldsEncryptedFiles(Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(dataFolder))))
            throw new VaultException($"the vault's key file '{file}' is missing, but the folder already holds encrypted files. " +
                                     "A new key could not open them: put vault.json back from a copy, or back up into an empty folder");

        Directory.CreateDirectory(dataFolder);
        byte[] salt = RandomNumberGenerator.GetBytes(16);
        byte[] newKey = Derive(password, salt, Iterations);
        File.WriteAllText(file, JsonSerializer.Serialize(new KeyFile(1, Convert.ToBase64String(salt), Iterations, Convert.ToBase64String(Check(newKey)))));
        return newKey;
    }

    private static bool HoldsEncryptedFiles(string? folder)
    {
        if (folder is null || !Directory.Exists(folder)) return false;
        var all = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = 0 };
        foreach (var f in Directory.EnumerateFiles(folder, "*" + Extension, all))
        {
            try { if (ReadHeader(f).Encrypted) return true; }
            catch (Exception ex) when (ex is IOException or VaultException or UnauthorizedAccessException) { }
        }
        return false;
    }

    private static byte[] Derive(string password, byte[] salt, int iterations) =>
        Rfc2898DeriveBytes.Pbkdf2(Encoding.UTF8.GetBytes(password), salt, iterations, HashAlgorithmName.SHA256, 32);

    private static byte[] Check(byte[] key) => HMACSHA256.HashData(key, "SyncSamurai vault check v1"u8);

    private static byte[] FileKey(byte[] vaultKey, ReadOnlySpan<byte> salt) =>
        HKDF.DeriveKey(HashAlgorithmName.SHA256, vaultKey, 32, salt.ToArray(), "SyncSamurai file key v1"u8.ToArray());

    private static void CopyTo(Stream from, Stream to, CancellationToken ct)
    {
        var buf = new byte[81920];
        int n;
        while ((n = from.Read(buf)) > 0)
        {
            ct.ThrowIfCancellationRequested();
            to.Write(buf, 0, n);
        }
    }

    internal static byte[] Nonce(byte[] prefix, long chunk)
    {
        var nonce = new byte[12];
        prefix.CopyTo(nonce, 0);
        BinaryPrimitives.WriteUInt32BigEndian(nonce.AsSpan(8), checked((uint)chunk));
        return nonce;
    }

    internal static byte[] Aad(byte[] header, long chunk, bool last)
    {
        var aad = new byte[header.Length + 9];
        header.CopyTo(aad, 0);
        BinaryPrimitives.WriteInt64BigEndian(aad.AsSpan(header.Length), chunk);
        aad[^1] = last ? (byte)1 : (byte)0;
        return aad;
    }

    private sealed class NonClosing(Stream inner) : Stream
    {
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() => inner.Flush();
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => inner.Write(buffer, offset, count);
    }
}

public sealed class VaultException(string message) : Exception(message);

/// <summary>Write side: buffers 1 MiB, seals it, writes [len][ciphertext][tag]. The final chunk is sealed on Dispose.</summary>
internal sealed class ChunkSealStream(Stream output, byte[] key, byte[] noncePrefix, byte[] header) : Stream
{
    private readonly AesGcm _aes = new(key, 16);
    private readonly byte[] _buf = new byte[VaultFile.ChunkSize];
    private int _fill;
    private long _chunk;
    private bool _done;

    public override void Write(byte[] buffer, int offset, int count)
    {
        while (count > 0)
        {
            if (_fill == _buf.Length) Seal(last: false);
            int n = Math.Min(count, _buf.Length - _fill);
            Buffer.BlockCopy(buffer, offset, _buf, _fill, n);
            _fill += n; offset += n; count -= n;
        }
    }

    private void Seal(bool last)
    {
        var cipher = new byte[_fill];
        var tag = new byte[16];
        _aes.Encrypt(VaultFile.Nonce(noncePrefix, _chunk), _buf.AsSpan(0, _fill), cipher, tag, VaultFile.Aad(header, _chunk, last));
        Span<byte> len = stackalloc byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(len, _fill);
        output.Write(len);
        output.Write(cipher);
        output.Write(tag);
        _chunk++;
        _fill = 0;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing && !_done)
        {
            _done = true;
            Seal(last: true); // always at least one (possibly empty) final chunk
            output.Flush();
            _aes.Dispose();
        }
        base.Dispose(disposing);
    }

    public override bool CanRead => false;
    public override bool CanSeek => false;
    public override bool CanWrite => true;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override void Flush() { }
    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
}

/// <summary>Read side: opens chunks one by one; refuses anything altered, reordered or cut short.</summary>
internal sealed class ChunkOpenStream(Stream input, byte[] key, byte[] noncePrefix, byte[] header) : Stream
{
    private readonly AesGcm _aes = new(key, 16);
    private byte[] _plain = [];
    private int _pos;
    private long _chunk;
    private bool _sawLast;

    public override int Read(byte[] buffer, int offset, int count)
    {
        if (_pos == _plain.Length)
        {
            if (_sawLast) return 0;
            NextChunk();
            if (_plain.Length == 0) return 0;
        }
        int n = Math.Min(count, _plain.Length - _pos);
        Buffer.BlockCopy(_plain, _pos, buffer, offset, n);
        _pos += n;
        return n;
    }

    private void NextChunk()
    {
        Span<byte> lenBytes = stackalloc byte[4];
        if (ReadFully(lenBytes) < 4) throw new VaultException("vault file is cut short (missing its last part)");
        int len = BinaryPrimitives.ReadInt32LittleEndian(lenBytes);
        if (len < 0 || len > VaultFile.ChunkSize) throw new VaultException("vault file is damaged");
        var cipher = new byte[len];
        var tag = new byte[16];
        if (ReadFully(cipher) < len || ReadFully(tag) < 16) throw new VaultException("vault file is cut short");

        var plain = new byte[len];
        // A full chunk can be the last one (file size a multiple of 1 MiB): try "not last" first, then "last".
        if (len == VaultFile.ChunkSize && TryOpen(cipher, tag, plain, last: false)) { }
        else if (TryOpen(cipher, tag, plain, last: true)) _sawLast = true;
        else throw new VaultException("vault file was altered, or the password is wrong");

        _chunk++;
        _plain = plain;
        _pos = 0;
    }

    private bool TryOpen(byte[] cipher, byte[] tag, byte[] plain, bool last)
    {
        try
        {
            _aes.Decrypt(VaultFile.Nonce(noncePrefix, _chunk), cipher, tag, plain, VaultFile.Aad(header, _chunk, last));
            return true;
        }
        catch (AuthenticationTagMismatchException) { return false; }
    }

    private int ReadFully(Span<byte> span)
    {
        int total = 0;
        while (total < span.Length)
        {
            int n = input.Read(span[total..]);
            if (n == 0) break;
            total += n;
        }
        return total;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) { _aes.Dispose(); input.Dispose(); }
        base.Dispose(disposing);
    }

    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override void Flush() { }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}
