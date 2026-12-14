using SyncSamurai.Core.Vault;
using SyncSamurai.Protocol;

namespace SyncSamurai.Tests;

public sealed class SafeFilesTests : IDisposable
{
    private readonly TestBed _bed = new();

    public void Dispose() => _bed.Dispose();

    [Fact]
    public void A_second_kept_copy_in_the_same_second_goes_beside_the_first()
    {
        string bin = Path.Combine(_bed.Root, "bin"), file = Path.Combine(_bed.Left, "f.txt");
        File.WriteAllText(file, "1");
        string first = SafeFiles.Keep(file, bin, "2026-12-14_101500", "sub/f.txt");
        File.WriteAllText(file, "2");
        string second = SafeFiles.Keep(file, bin, "2026-12-14_101500", "sub/f.txt");
        Assert.Equal("1", File.ReadAllText(first));
        Assert.Equal("2", File.ReadAllText(second));
        foreach (var folder in Directory.GetDirectories(bin)) // both are still cleaned up when they get old
            Assert.True(SafeFiles.TryParseStamp(Path.GetFileName(folder), out var when) && when == new DateTime(2026, 12, 14, 10, 15, 0));
        Assert.False(SafeFiles.TryParseStamp("2026-12-14_101500 copy", out _));
    }

    [Fact]
    public void A_failed_vault_restore_leaves_the_existing_file()
    {
        string vaultFile = Path.Combine(_bed.Left, "a.txt" + VaultFile.Extension), dest = Path.Combine(_bed.Right, "a.txt");
        byte[] key = VaultFile.UnlockOrCreate(Path.Combine(_bed.Left, "_ssync"), "pw");
        using (var output = File.Create(vaultFile))
            VaultFile.Write(new MemoryStream("backed up"u8.ToArray()), output, 9, DateTime.UtcNow.Ticks, false, key, default);
        File.WriteAllText(dest, "keep me");

        Assert.ThrowsAny<Exception>(() => VaultFile.RestoreTo(vaultFile, dest, new byte[32]));
        Assert.Equal("keep me", File.ReadAllText(dest));
        Assert.Single(Directory.GetFiles(_bed.Right));

        VaultFile.RestoreTo(vaultFile, dest, key);
        Assert.Equal("backed up", File.ReadAllText(dest));
    }
}
