using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using SyncSamurai.Core;

namespace SyncSamurai.Receiver;

/// <summary>Raised when a saved-pairings file can't be read: wrong passphrase, damaged or not one of ours.</summary>
public sealed class PairingBackupException : Exception
{
    public PairingBackupException(string message) : base(message) { }
}

/// <summary>What a saved-pairings file holds, once opened.</summary>
public sealed class PairingPayload
{
    public int Version { get; set; } = 1;
    public DateTime CreatedUtc { get; set; }
    public string PcFolderName { get; set; } = ReceiverConfig.DefaultPcFolder;
    public string MobileFolderName { get; set; } = ReceiverConfig.DefaultMobileFolder;
    public List<DeviceRecord> Devices { get; set; } = new();
    /// <summary>The receiver's certificate with its private key (PFX) and that file's password. This is the secret the devices trust.</summary>
    public byte[] CertificatePfx { get; set; } = Array.Empty<byte>();
    public string CertificatePassword { get; set; } = "";
}

public sealed record PairingImportResult(int DevicesImported, int DevicesBefore, bool SameCertificate);

/// <summary>
/// Saves the paired devices to one file and brings them back (after a reinstall, or on a new PC) so each device keeps working
/// without being paired again.
///
/// What makes a device trust this PC is the receiver's certificate (the device remembers its fingerprint), and what makes this PC
/// trust the device is a token whose hash is in the device list (the token itself only exists on the device). So the file carries
/// the certificate with its private key and the device list. Because the private key is what lets a program pose as this PC, the
/// file is encrypted: a passphrase (at least 12 characters) goes through PBKDF2-SHA256 (600,000 rounds, random salt) into an
/// AES-256-GCM key, and the header is authenticated too, so a wrong passphrase or any change is refused. The Windows-protected
/// copy of the certificate password in receiver.json only works for this Windows account, so the file holds the real password
/// and it is protected again for the account that imports it.
/// </summary>
public static class PairingBackup
{
    public const string Extension = ".sspairings";
    public const int MinPassphrase = 12;
    private const int Rounds = 600_000;
    private static readonly byte[] Magic = "SSPAIR01"u8.ToArray();

    public static bool HasSomethingToSave(AppPaths paths)
    {
        var cfg = ReceiverConfig.Load(paths);
        return cfg.Devices.Count > 0 && File.Exists(ReceiverConfig.CertFileOf(paths)) && cfg.CertPassword is not null;
    }

    public static void Export(AppPaths paths, string passphrase, string file)
    {
        CheckPassphrase(passphrase);
        var cfg = ReceiverConfig.Load(paths);
        if (!HasSomethingToSave(paths)) throw new PairingBackupException("There are no paired devices to save yet.");
        var payload = new PairingPayload
        {
            CreatedUtc = DateTime.UtcNow,
            PcFolderName = cfg.PcFolderName,
            MobileFolderName = cfg.MobileFolderName,
            Devices = cfg.Devices,
            CertificatePfx = File.ReadAllBytes(ReceiverConfig.CertFileOf(paths)),
            CertificatePassword = Secrets.Unprotect(cfg.CertPassword!),
        };
        byte[] plain = JsonSerializer.SerializeToUtf8Bytes(payload, JobStore.Json);
        try
        {
            string tmp = file + ".tmp";
            File.WriteAllBytes(tmp, Encrypt(plain, passphrase));
            File.Move(tmp, file, overwrite: true);
        }
        finally { CryptographicOperations.ZeroMemory(plain); }
    }

    public static PairingPayload Open(string file, string passphrase)
    {
        byte[] data;
        try { data = File.ReadAllBytes(file); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { throw new PairingBackupException("The file could not be read: " + ex.Message); }
        byte[] plain = Decrypt(data, passphrase);
        try
        {
            var p = JsonSerializer.Deserialize<PairingPayload>(plain, JobStore.Json);
            if (p is null || p.Version != 1 || p.CertificatePfx.Length == 0) throw new PairingBackupException("This file isn't a SyncSamurai Pro paired-devices file.");
            return p;
        }
        catch (JsonException) { throw new PairingBackupException("This file isn't a SyncSamurai Pro paired-devices file."); }
        finally { CryptographicOperations.ZeroMemory(plain); }
    }

    /// <summary>The fingerprint the devices know this PC by.</summary>
    public static string Thumbprint(PairingPayload p)
    {
        try { using var c = new X509Certificate2(p.CertificatePfx, p.CertificatePassword, X509KeyStorageFlags.Exportable); return c.Thumbprint; }
        catch (CryptographicException) { throw new PairingBackupException("The certificate in the file can't be used."); }
    }

    public static string? CurrentThumbprint(AppPaths paths)
    {
        try
        {
            var cfg = ReceiverConfig.Load(paths);
            string file = ReceiverConfig.CertFileOf(paths);
            if (!File.Exists(file) || cfg.CertPassword is null) return null;
            using var c = new X509Certificate2(file, Secrets.Unprotect(cfg.CertPassword), X509KeyStorageFlags.Exportable);
            return c.Thumbprint;
        }
        catch (Exception ex) when (ex is CryptographicException or IOException) { return null; }
    }

    /// <summary>
    /// Brings the saved devices back. The same certificate: the saved devices are added to (or update) the ones already here.
    /// A different certificate: this PC's present devices trust the other certificate, so they are replaced by the saved ones
    /// (the present settings are first copied to "receiver.before-import.json/.pfx" in the data folder). The backup folder and
    /// port of this PC are kept as they are.
    /// </summary>
    public static PairingImportResult Apply(AppPaths paths, PairingPayload p)
    {
        string newPrint = Thumbprint(p);
        string? oldPrint = CurrentThumbprint(paths);
        bool same = string.Equals(oldPrint, newPrint, StringComparison.OrdinalIgnoreCase);
        int before = ReceiverConfig.Load(paths).Devices.Count;
        Directory.CreateDirectory(paths.DataDir);

        if (!same)
        {
            string cfgFile = ReceiverConfig.FileOf(paths), pfx = ReceiverConfig.CertFileOf(paths);
            if (File.Exists(cfgFile)) File.Copy(cfgFile, Path.Combine(paths.DataDir, "receiver.before-import.json"), overwrite: true);
            if (File.Exists(pfx)) File.Copy(pfx, Path.Combine(paths.DataDir, "receiver.before-import.pfx"), overwrite: true);
            string tmp = pfx + ".tmp";
            File.WriteAllBytes(tmp, p.CertificatePfx);
            File.Move(tmp, pfx, overwrite: true);
        }
        ReceiverConfig.Update(paths, c =>
        {
            if (same)
            {
                foreach (var d in p.Devices)
                {
                    int i = c.Devices.FindIndex(x => x.Id == d.Id);
                    if (i >= 0) c.Devices[i] = d; else c.Devices.Add(d);
                }
            }
            else
            {
                c.Devices = p.Devices;
                c.PcFolderName = p.PcFolderName;
                c.MobileFolderName = p.MobileFolderName;
                c.CertPassword = Secrets.Protect(p.CertificatePassword);
            }
            c.Pairing = null;
        });
        return new PairingImportResult(p.Devices.Count, before, same);
    }

    private static void CheckPassphrase(string passphrase)
    {
        if (passphrase.Length < MinPassphrase)
            throw new PairingBackupException($"Please use a passphrase of at least {MinPassphrase} characters.");
    }

    private static byte[] Key(string passphrase, byte[] salt, int rounds) =>
        Rfc2898DeriveBytes.Pbkdf2(Encoding.UTF8.GetBytes(passphrase), salt, rounds, HashAlgorithmName.SHA256, 32);

    // file = magic(8) | rounds(4) | salt(16) | nonce(12) | tag(16) | ciphertext; the first 12 bytes are authenticated too
    private static byte[] Encrypt(byte[] plain, string passphrase)
    {
        byte[] salt = RandomNumberGenerator.GetBytes(16), nonce = RandomNumberGenerator.GetBytes(12), tag = new byte[16], cipher = new byte[plain.Length];
        byte[] header = new byte[12];
        Magic.CopyTo(header, 0);
        BitConverter.GetBytes(Rounds).CopyTo(header, 8);
        byte[] key = Key(passphrase, salt, Rounds);
        try
        {
            using var aes = new AesGcm(key, 16);
            aes.Encrypt(nonce, plain, cipher, tag, header);
        }
        finally { CryptographicOperations.ZeroMemory(key); }
        return header.Concat(salt).Concat(nonce).Concat(tag).Concat(cipher).ToArray();
    }

    private static byte[] Decrypt(byte[] data, string passphrase)
    {
        const int head = 12 + 16 + 12 + 16;
        if (data.Length < head || !data.AsSpan(0, 8).SequenceEqual(Magic))
            throw new PairingBackupException("This isn't a SyncSamurai Pro paired-devices file.");
        int rounds = BitConverter.ToInt32(data, 8);
        if (rounds is < 100_000 or > 10_000_000) throw new PairingBackupException("This file is damaged.");
        byte[] salt = data[12..28], nonce = data[28..40], tag = data[40..56], cipher = data[56..], plain = new byte[cipher.Length];
        byte[] key = Key(passphrase, salt, rounds);
        try
        {
            using var aes = new AesGcm(key, 16);
            aes.Decrypt(nonce, cipher, tag, plain, data.AsSpan(0, 12));
            return plain;
        }
        catch (CryptographicException) { throw new PairingBackupException("The passphrase is wrong, or the file has been damaged or changed."); }
        finally { CryptographicOperations.ZeroMemory(key); }
    }
}
