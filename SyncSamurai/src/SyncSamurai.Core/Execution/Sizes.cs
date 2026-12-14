using System.Globalization;

namespace SyncSamurai.Core.Execution;

public static class Sizes
{
    public static string Bytes(long b)
    {
        string[] units = ["B", "KB", "MB", "GB", "TB", "PB"];
        double v = b;
        int u = 0;
        while (v >= 1024 && u < units.Length - 1) { v /= 1024; u++; }
        return u == 0 ? $"{b} B" : v.ToString(v >= 100 ? "N0" : "N2", CultureInfo.CurrentCulture) + " " + units[u];
    }
}
