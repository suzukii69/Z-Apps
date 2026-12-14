using System.Text;

namespace SyncSamurai.Receiver;

/// <summary>
/// Turns names from any device into names Windows can store. Characters Windows refuses (and trailing dots or
/// spaces) become %XX, reserved names like CON get a leading %, and over-long names are shortened with a hash.
/// The original name is always kept in the device's index, so a restore gives back exactly what the device had.
/// </summary>
public static class PathMapper
{
    private static readonly HashSet<string> Reserved = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL", "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
    };

    public static string SafeSegment(string segment)
    {
        var sb = new StringBuilder(segment.Length);
        for (int i = 0; i < segment.Length; i++)
        {
            char c = segment[i];
            bool trailing = i == segment.Length - 1 && (c == '.' || c == ' ');
            if (c < 32 || c is '<' or '>' or ':' or '"' or '\\' or '|' or '?' or '*' or '%' || trailing)
                sb.Append('%').Append(((int)c).ToString("X2"));
            else sb.Append(c);
        }
        string s = sb.ToString();
        string stem = s.Split('.')[0];
        if (Reserved.Contains(stem)) s = "%" + s;
        if (s.Length > 200)
        {
            string hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(segment)))[..12];
            string ext = Path.GetExtension(s);
            if (ext.Length > 20) ext = "";
            s = s[..(200 - ext.Length - 13)] + "~" + hash + ext;
        }
        return s.Length == 0 ? "%" : s;
    }

    /// <summary>"DCIM/Camera/a:b.jpg" → "DCIM\Camera\a%3Ab.jpg".</summary>
    public static string ToStored(string devicePath) =>
        string.Join('\\', devicePath.Split('/').Select(SafeSegment));
}
