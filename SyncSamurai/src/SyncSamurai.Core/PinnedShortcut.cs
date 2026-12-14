using System.Text;

namespace SyncSamurai.Core;

/// <summary>
/// Is this taskbar pin ours? Windows names a pin after whichever shortcut it came from, so the name alone isn't enough:
/// the shortcut file is also searched for the program it starts.
/// </summary>
public static class PinnedShortcut
{
    private const string Program = "SyncSamurai.exe";

    public static bool IsSyncSamurai(string shortcut)
    {
        if (Path.GetFileNameWithoutExtension(shortcut).Contains("SyncSamurai", StringComparison.OrdinalIgnoreCase)) return true;
        try
        {
            if (new FileInfo(shortcut).Length > 256 * 1024) return false;   // a shortcut is a few KB
            byte[] bytes = File.ReadAllBytes(shortcut);
            // Paths are stored as plain text, as UTF-16, or both; UTF-16 text may start at an odd or an even byte.
            return Mentions(Encoding.Latin1.GetString(bytes))
                || Mentions(Encoding.Unicode.GetString(bytes))
                || (bytes.Length > 1 && Mentions(Encoding.Unicode.GetString(bytes, 1, bytes.Length - 1)));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    private static bool Mentions(string text) => text.Contains('\\' + Program, StringComparison.OrdinalIgnoreCase);
}
