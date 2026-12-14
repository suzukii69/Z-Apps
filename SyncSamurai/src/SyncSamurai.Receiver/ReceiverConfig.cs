using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using SyncSamurai.Core;
using SyncSamurai.Protocol;

namespace SyncSamurai.Receiver;

/// <summary>A phone, PC, Mac or Linux machine paired with this receiver.</summary>
/// <summary>The unit of "also ask when a device hasn't been backed up for ...".</summary>
public enum OverdueUnit { Minutes, Hours, Days, Weeks, BiWeekly, Months, SemiAnnual, Years }

public static class OverduePeriods
{
    /// <summary>Longest amount accepted (keeps the time span far inside what a TimeSpan can hold).</summary>
    public const int MaxAmount = 9999;

    public static readonly (OverdueUnit Unit, string Label)[] Units =
    {
        (OverdueUnit.Minutes, "minutes"), (OverdueUnit.Hours, "hours"), (OverdueUnit.Days, "days"), (OverdueUnit.Weeks, "weeks (weekly)"),
        (OverdueUnit.BiWeekly, "bi-weekly (2-week periods)"), (OverdueUnit.Months, "months"),
        (OverdueUnit.SemiAnnual, "semi-annual (6-month periods)"), (OverdueUnit.Years, "years"),
    };

    /// <summary>A month is counted as 30 days and a year as 365.</summary>
    public static TimeSpan Span(int amount, OverdueUnit unit)
    {
        int n = Math.Clamp(amount, 0, MaxAmount);
        return unit switch
        {
            OverdueUnit.Minutes => TimeSpan.FromMinutes(n),
            OverdueUnit.Hours => TimeSpan.FromHours(n),
            OverdueUnit.Days => TimeSpan.FromDays(n),
            OverdueUnit.Weeks => TimeSpan.FromDays(7.0 * n),
            OverdueUnit.BiWeekly => TimeSpan.FromDays(14.0 * n),
            OverdueUnit.Months => TimeSpan.FromDays(30.0 * n),
            OverdueUnit.SemiAnnual => TimeSpan.FromDays(182.0 * n),
            _ => TimeSpan.FromDays(365.0 * n),
        };
    }

    /// <summary>"5 minutes", "3 hours", "3 days", "2 months", "1 year" for how long ago something was.</summary>
    public static string Ago(TimeSpan age)
    {
        static string Plural(long n, string one) => n == 1 ? $"1 {one}" : $"{n} {one}s";
        if (age.TotalMinutes < 120) return Plural(Math.Max(1, (long)age.TotalMinutes), "minute");
        if (age.TotalHours < 48) return Plural((long)age.TotalHours, "hour");
        if (age.TotalDays < 60) return Plural((long)age.TotalDays, "day");
        if (age.TotalDays < 365) return Plural((long)(age.TotalDays / 30), "month");
        return Plural((long)(age.TotalDays / 365), "year");
    }
}

public sealed class DeviceRecord
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = "";
    public string Platform { get; set; } = "";
    public string AgentVersion { get; set; } = "";
    /// <summary>SHA-256 of the device token; the token itself is only ever on the device.</summary>
    public string TokenHash { get; set; } = "";
    /// <summary>Folder name under the backup folder (unique, file-system safe).</summary>
    public string Folder { get; set; } = "";
    public DateTime PairedUtc { get; set; }
    public DateTime? LastSeenUtc { get; set; }
    public DateTime? LastBackupUtc { get; set; }
    public string LastResult { get; set; } = "";
    public List<string> Resources { get; set; } = new();
    /// <summary>Ask the user when this device needs backing up (while monitoring is on).</summary>
    public bool Watch { get; set; } = true;
    /// <summary>Jobs set up in the app for this device.</summary>
    public List<PcJobRecord> Jobs { get; set; } = new();
    /// <summary>New settings for jobs made on the device, waiting for it to take them.</summary>
    public List<JobChange> Changes { get; set; } = new();
    /// <summary>Starts and stops asked for on this PC, waiting for the device to take them.</summary>
    public List<QueuedCommand> Commands { get; set; } = new();
    /// <summary>When each job's backup last finished, for sorting them by date.</summary>
    public Dictionary<string, DateTime> JobTimes { get; set; } = new();

    /// <summary>Notes that a job's backup has just finished.</summary>
    public void Finished(string job)
    {
        JobTimes[job] = DateTime.UtcNow;
        while (JobTimes.Count > 200) JobTimes.Remove(JobTimes.MinBy(t => t.Value).Key);
    }
}

/// <summary>A <see cref="DeviceCommand"/> and when it was asked for: a device that stays away doesn't get it days later.</summary>
public sealed record QueuedCommand(string Id, string Action, string Job, DateTime AskedUtc);

/// <summary>A short-lived pairing code (only its hash is stored).</summary>
public sealed class PendingPairing
{
    public string CodeHash { get; set; } = "";
    public DateTime ExpiresUtc { get; set; }
    public int FailedAttempts { get; set; }
}

/// <summary>
/// receiver.json in the data folder. Shared by the desktop app, the service and "ssync serve" (only one of them
/// runs the receiver at a time; the others just edit settings and devices).
/// </summary>
public sealed class ReceiverConfig
{
    public bool Enabled { get; set; }
    public int Port { get; set; } = Api.DefaultPort;
    public string BackupRoot { get; set; } = DefaultBackupRoot();
    public string ServerName { get; set; } = Environment.MachineName;
    /// <summary>Folder (inside the backup folder) that holds the backups of PCs, Macs and Linux machines.</summary>
    public string PcFolderName { get; set; } = DefaultPcFolder;
    /// <summary>Folder (inside the backup folder) that holds the backups of phones and tablets.</summary>
    public string MobileFolderName { get; set; } = DefaultMobileFolder;
    /// <summary>Old versions and removed files are kept this many days (0 = forever).</summary>
    public int KeepDays { get; set; } = 30;
    /// <summary>Devices never fill a drive of this PC beyond this, in percent (see <see cref="StorageLimit"/>).</summary>
    public double MaxFillPercent { get; set; } = StorageLimit.Default;
    /// <summary>The app watches the paired devices and asks the user when one needs backing up.</summary>
    public bool MonitorDevices { get; set; }
    /// <summary>With monitoring on, also ask when a device's last backup is this old (0 = only when files changed).</summary>
    public int OverdueHours { get; set; } = 24;
    /// <summary>How many <see cref="OverdueUnit"/>s make a backup "old" (0 = only when files changed). Null in a file saved by an
    /// older version: then <see cref="OverdueHours"/> hours is used.</summary>
    public int? OverdueAmount { get; set; }
    public OverdueUnit OverdueUnit { get; set; } = OverdueUnit.Hours;

    /// <summary>How old the last backup may be before the user is asked (zero = never ask because of age).</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public TimeSpan OverdueAfter =>
        OverdueAmount is int n ? OverduePeriods.Span(n, OverdueUnit) : TimeSpan.FromHours(Math.Max(0, OverdueHours));
    public List<DeviceRecord> Devices { get; set; } = new();
    public PendingPairing? Pairing { get; set; }
    /// <summary>The certificate's PFX password, DPAPI-protected.</summary>
    public string? CertPassword { get; set; }

    public const string DefaultPcFolder = "Remote_PC_Backups";
    public const string DefaultMobileFolder = "Remote_Mobile_Device_Backups";

    /// <summary>Phones and tablets (Android, iOS/iPadOS) go in the mobile folder; everything else in the PC folder.</summary>
    public static bool IsMobile(string platform) =>
        platform.Equals("Android", StringComparison.OrdinalIgnoreCase) || platform.StartsWith("iOS", StringComparison.OrdinalIgnoreCase)
        || platform.StartsWith("iPad", StringComparison.OrdinalIgnoreCase) || platform.StartsWith("iPhone", StringComparison.OrdinalIgnoreCase);

    public static string DefaultBackupRoot() =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "SyncSamurai Device Backups");

    private static readonly object FileGate = new();
    public static string FileOf(AppPaths p) => Path.Combine(p.DataDir, "receiver.json");
    public static string CertFileOf(AppPaths p) => Path.Combine(p.DataDir, "receiver.pfx");

    public static ReceiverConfig Load(AppPaths paths)
    {
        lock (FileGate)
        {
            try { return JsonSerializer.Deserialize<ReceiverConfig>(File.ReadAllText(FileOf(paths)), JobStore.Json) ?? new(); }
            catch { return new(); }
        }
    }

    public void Save(AppPaths paths)
    {
        lock (FileGate)
        {
            Directory.CreateDirectory(paths.DataDir);
            string tmp = FileOf(paths) + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(this, JobStore.Json));
            File.Move(tmp, FileOf(paths), overwrite: true);
        }
    }

    /// <summary>Loads, changes and saves in one step, so the app and the receiver don't overwrite each other's changes.</summary>
    public static ReceiverConfig Update(AppPaths paths, Action<ReceiverConfig> change)
    {
        lock (FileGate)
        {
            var c = Load(paths);
            change(c);
            c.Save(paths);
            return c;
        }
    }

    // ---------- pairing ----------

    public static readonly TimeSpan PairingLifetime = TimeSpan.FromMinutes(10);

    /// <summary>Opens pairing for 10 minutes and returns the 6-digit code to type on the device.</summary>
    public static string StartPairing(AppPaths paths)
    {
        string code = RandomNumberGenerator.GetInt32(0, 1_000_000).ToString("D6");
        Update(paths, c => c.Pairing = new PendingPairing { CodeHash = Hash(code), ExpiresUtc = DateTime.UtcNow + PairingLifetime });
        return code;
    }

    public static void StopPairing(AppPaths paths) => Update(paths, c => c.Pairing = null);

    public bool PairingOpen => Pairing is { } p && p.ExpiresUtc > DateTime.UtcNow;

    public static string Hash(string secret) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(secret)));

    public static bool SameHash(string a, string b) =>
        CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(a), Encoding.ASCII.GetBytes(b));

    public DeviceRecord? DeviceForToken(string token)
    {
        string h = Hash(token);
        return Devices.FirstOrDefault(d => SameHash(d.TokenHash, h));
    }

    /// <summary>A folder name for a new device: its name made file-system safe, made unique.</summary>
    public string NewDeviceFolder(string deviceName, string platform = "")
    {
        string baseName = PathMapper.SafeSegment(deviceName.Trim().Length == 0 ? "Device" : deviceName.Trim());
        string group = IsMobile(platform) ? MobileFolderName : PcFolderName;
        group = PathMapper.SafeSegment(string.IsNullOrWhiteSpace(group) ? (IsMobile(platform) ? DefaultMobileFolder : DefaultPcFolder) : group.Trim());
        string name = Path.Combine(group, baseName);
        for (int i = 2; Devices.Any(d => d.Folder.Equals(name, StringComparison.OrdinalIgnoreCase)); i++) name = Path.Combine(group, $"{baseName} ({i})");
        return name;
    }
}

/// <summary>The receiver's self-signed HTTPS certificate (created once, kept in the data folder).</summary>
public static class ReceiverCertificate
{
    public static X509Certificate2 LoadOrCreate(AppPaths paths)
    {
        var cfg = ReceiverConfig.Load(paths);
        string file = ReceiverConfig.CertFileOf(paths);
        if (File.Exists(file) && cfg.CertPassword is { } protectedPw)
        {
            try
            {
                var existing = new X509Certificate2(file, Secrets.Unprotect(protectedPw), X509KeyStorageFlags.Exportable);
                if (existing.NotAfter > DateTime.Now.AddDays(30)) return existing;
            }
            catch (CryptographicException) { /* unreadable: make a new one (devices will need to pair again) */ }
        }

        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var req = new CertificateRequest($"CN=SyncSamurai receiver on {Environment.MachineName}", key, HashAlgorithmName.SHA256);
        req.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        req.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
        req.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(new OidCollection { new("1.3.6.1.5.5.7.3.1") }, false));
        var san = new SubjectAlternativeNameBuilder();
        san.AddDnsName(Environment.MachineName);
        san.AddDnsName("localhost");
        req.CertificateExtensions.Add(san.Build());
        using var cert = req.CreateSelfSigned(DateTimeOffset.Now.AddDays(-1), DateTimeOffset.Now.AddYears(10));

        string password = Convert.ToBase64String(RandomNumberGenerator.GetBytes(24));
        File.WriteAllBytes(file, cert.Export(X509ContentType.Pfx, password));
        ReceiverConfig.Update(paths, c => c.CertPassword = Secrets.Protect(password));
        return new X509Certificate2(file, password, X509KeyStorageFlags.Exportable);
    }

    public static string? FingerprintIfExists(AppPaths paths)
    {
        try { return File.Exists(ReceiverConfig.CertFileOf(paths)) ? Api.Fingerprint(LoadOrCreate(paths).RawData) : null; }
        catch { return null; }
    }
}
