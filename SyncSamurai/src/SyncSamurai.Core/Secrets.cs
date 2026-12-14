using System.Security.Cryptography;
using System.Text;

namespace SyncSamurai.Core;

/// <summary>
/// Keeps passwords (vault password, e-mail password) out of plain text: they are protected with Windows DPAPI
/// for the current user, so only this Windows account on this PC can read them back.
/// </summary>
public static class Secrets
{
    private static readonly byte[] Entropy = "SyncSamurai secret v1"u8.ToArray();

    public static string Protect(string plain)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("Saved passwords need Windows.");
        return Convert.ToBase64String(ProtectedData.Protect(Encoding.UTF8.GetBytes(plain), Entropy, DataProtectionScope.CurrentUser));
    }

    public static string Unprotect(string protectedText)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("Saved passwords need Windows.");
        return Encoding.UTF8.GetString(ProtectedData.Unprotect(Convert.FromBase64String(protectedText), Entropy, DataProtectionScope.CurrentUser));
    }
}
