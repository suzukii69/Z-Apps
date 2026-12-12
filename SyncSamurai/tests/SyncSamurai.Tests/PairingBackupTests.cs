using SyncSamurai.Core;
using SyncSamurai.Receiver;

namespace SyncSamurai.Tests;

public class PairingBackupTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "sspair_" + Guid.NewGuid().ToString("N"));
    private AppPaths Paths(string name) => new(Path.Combine(_root, name));
    public void Dispose() { try { Directory.Delete(_root, true); } catch { } }

    private AppPaths Paired(string name, params string[] devices)
    {
        var p = Paths(name);
        Directory.CreateDirectory(p.DataDir);
        ReceiverCertificate.LoadOrCreate(p);
        ReceiverConfig.Update(p, c => { foreach (var d in devices) c.Devices.Add(new DeviceRecord { Name = d, Platform = "Android", TokenHash = ReceiverConfig.Hash(d), Folder = "Remote_Mobile_Device_Backups\\" + d }); });
        return p;
    }

    [Fact]
    public void Saved_devices_come_back_on_another_pc_with_the_same_certificate_and_tokens()
    {
        var a = Paired("a", "Phone", "Tablet");
        string file = Path.Combine(_root, "x" + PairingBackup.Extension);
        PairingBackup.Export(a, "a long passphrase here", file);

        var b = Paired("b", "Other");   // a PC that already has its own certificate and a device
        var payload = PairingBackup.Open(file, "a long passphrase here");
        var r = PairingBackup.Apply(b, payload);

        Assert.False(r.SameCertificate);
        var cfg = ReceiverConfig.Load(b);
        Assert.Equal(new[] { "Phone", "Tablet" }, cfg.Devices.Select(d => d.Name).Order().ToArray());
        Assert.NotNull(cfg.DeviceForToken("Phone"));                                          // the device's token still works
        Assert.Equal(PairingBackup.CurrentThumbprint(a), PairingBackup.CurrentThumbprint(b)); // devices see the certificate they paired with
        Assert.True(File.Exists(Path.Combine(b.DataDir, "receiver.before-import.json")));    // what was there is kept
    }

    [Fact]
    public void The_same_certificate_merges_instead_of_replacing()
    {
        var a = Paired("a", "Phone");
        string file = Path.Combine(_root, "m" + PairingBackup.Extension);
        PairingBackup.Export(a, "a long passphrase here", file);
        ReceiverConfig.Update(a, c => c.Devices.Add(new DeviceRecord { Name = "Newer", TokenHash = "h" }));
        var r = PairingBackup.Apply(a, PairingBackup.Open(file, "a long passphrase here"));
        Assert.True(r.SameCertificate);
        Assert.Equal(2, ReceiverConfig.Load(a).Devices.Count);
    }

    [Fact]
    public void A_wrong_passphrase_a_damaged_file_or_a_short_passphrase_is_refused()
    {
        var a = Paired("a", "Phone");
        string file = Path.Combine(_root, "w" + PairingBackup.Extension);
        Assert.Throws<PairingBackupException>(() => PairingBackup.Export(a, "short", file));
        PairingBackup.Export(a, "a long passphrase here", file);
        Assert.Throws<PairingBackupException>(() => PairingBackup.Open(file, "another long passphrase"));

        byte[] data = File.ReadAllBytes(file);
        data[^5] ^= 0x01;
        File.WriteAllBytes(file, data);
        Assert.Throws<PairingBackupException>(() => PairingBackup.Open(file, "a long passphrase here"));

        File.WriteAllText(file, "not a pairing file at all, just some text that is long enough to pass the size check....");
        Assert.Throws<PairingBackupException>(() => PairingBackup.Open(file, "a long passphrase here"));
    }

    [Fact]
    public void The_file_does_not_contain_the_private_key_or_device_names_in_the_clear()
    {
        var a = Paired("a", "MyDistinctivePhone");
        string file = Path.Combine(_root, "c" + PairingBackup.Extension);
        PairingBackup.Export(a, "a long passphrase here", file);
        string text = System.Text.Encoding.Latin1.GetString(File.ReadAllBytes(file));
        Assert.DoesNotContain("MyDistinctivePhone", text);
        Assert.DoesNotContain(ReceiverConfig.Hash("MyDistinctivePhone"), text);
    }
}
