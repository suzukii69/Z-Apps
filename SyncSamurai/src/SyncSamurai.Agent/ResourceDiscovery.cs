namespace SyncSamurai.Agent;

/// <summary>Folders worth offering on this machine. Only ones that exist and can be read are listed.</summary>
public static class ResourceDiscovery
{
    public sealed record Suggestion(string Name, string Path, string Kind);

    public static List<Suggestion> Suggest()
    {
        var list = new List<Suggestion>();
        string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

        void Add(string name, string? path, string kind = "folder")
        {
            if (string.IsNullOrEmpty(path) || !Readable(path)) return;
            if (list.Any(s => string.Equals(s.Path, path, OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase))) return;
            list.Add(new Suggestion(name, path, kind));
        }

        Add("Documents", Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments));
        Add("Desktop", Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory));
        Add("Pictures", Environment.GetFolderPath(Environment.SpecialFolder.MyPictures));
        Add("Music", Environment.GetFolderPath(Environment.SpecialFolder.MyMusic));
        Add("Videos", OperatingSystem.IsMacOS() ? Path.Combine(home, "Movies") : Environment.GetFolderPath(Environment.SpecialFolder.MyVideos));
        Add("Downloads", Path.Combine(home, "Downloads"));
        if (OperatingSystem.IsMacOS()) Add("iCloud Drive (downloaded files)", Path.Combine(home, "Library", "Mobile Documents", "com~apple~CloudDocs"));
        if (OperatingSystem.IsWindows()) Add("OneDrive (downloaded files)", Environment.GetEnvironmentVariable("OneDrive"));
        Add("Home folder", home, "home");

        // Other drives: fixed disks on Windows, mounted volumes on Linux and macOS.
        try
        {
            foreach (var d in DriveInfo.GetDrives())
            {
                if (!d.IsReady) continue;
                bool wanted = OperatingSystem.IsWindows()
                    ? d.DriveType is DriveType.Fixed or DriveType.Removable && !d.Name.StartsWith(Path.GetPathRoot(Environment.SystemDirectory)!, StringComparison.OrdinalIgnoreCase)
                    : d.DriveType is DriveType.Fixed or DriveType.Removable &&
                      (d.Name.StartsWith("/media/") || d.Name.StartsWith("/mnt/") || d.Name.StartsWith("/run/media/") || d.Name.StartsWith("/Volumes/"))
                      && d.Name != "/Volumes/Macintosh HD";
                if (wanted) Add($"Drive {d.Name.TrimEnd('\\', '/')}" + (d.VolumeLabel is { Length: > 0 } l ? $" ({l})" : ""), d.RootDirectory.FullName, "drive");
            }
        }
        catch { /* some platforms refuse to list drives */ }
        return list;
    }

    public static bool Readable(string path)
    {
        try { return Directory.Exists(path) && Directory.EnumerateFileSystemEntries(path).Take(1).Count() >= 0; }
        catch { return false; }
    }

    /// <summary>Sensible things to leave out of a home folder or drive backup.</summary>
    public static List<string> DefaultExcludes(string kind) => kind switch
    {
        "home" => ["*.tmp", "Cache/", "Caches/", ".cache/", "node_modules/", ".Trash/", "AppData/Local/Temp/", "Library/Caches/", ".local/share/Trash/"],
        "drive" => ["$RECYCLE.BIN/", "System Volume Information/", "*.tmp", ".Trashes/", ".Spotlight-V100/", ".fseventsd/"],
        _ => ["*.tmp", "~$*", "Thumbs.db", ".DS_Store"],
    };
}
