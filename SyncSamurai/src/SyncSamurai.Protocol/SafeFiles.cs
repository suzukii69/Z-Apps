namespace SyncSamurai.Protocol;

/// <summary>Rules for writing next to the user's files without ever destroying one of them.</summary>
public static class SafeFiles
{
    public const string StampFormat = "yyyy-MM-dd_HHmmss";

    /// <summary>
    /// A temporary name beside <paramref name="target"/> that no file has. It ends with <paramref name="suffix"/>, so scans
    /// still leave it out, and has a random part, so it can't be a file the user already made.
    /// </summary>
    public static string TempFor(string target, string suffix)
    {
        string name;
        do name = $"{target}.{Guid.NewGuid().ToString("N")[..8]}{suffix}";
        while (File.Exists(name) || Directory.Exists(name));
        return name;
    }

    /// <summary>
    /// Moves an old or removed file to <c>bin\date_time\rel</c>. When that place is already taken (two runs in the same
    /// second), "date_time_2", "_3"… is used, so a kept copy is never replaced by a later one.
    /// </summary>
    public static string Keep(string file, string bin, string stamp, string rel)
    {
        rel = rel.Replace('/', Path.DirectorySeparatorChar);
        string kept = Path.Combine(bin, stamp, rel);
        for (int n = 2; File.Exists(kept) || Directory.Exists(kept); n++) kept = Path.Combine(bin, $"{stamp}_{n}", rel);
        Directory.CreateDirectory(Path.GetDirectoryName(kept)!);
        if (Directory.Exists(file) && new DirectoryInfo(file).LinkTarget is not null) Directory.Move(file, kept);
        else File.Move(file, kept);
        return kept;
    }

    /// <summary>The time a folder made by <see cref="Keep"/> stands for, with or without its "_2".</summary>
    public static bool TryParseStamp(string folderName, out DateTime time)
    {
        time = default;
        int length = StampFormat.Length;
        if (folderName.Length < length) return false;
        string rest = folderName[length..];
        if (rest.Length > 0 && !(rest[0] == '_' && int.TryParse(rest[1..], out _))) return false;
        return DateTime.TryParseExact(folderName[..length], StampFormat, System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.None, out time);
    }
}
