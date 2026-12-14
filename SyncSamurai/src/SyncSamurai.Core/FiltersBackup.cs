using System.Text.Json;
using SyncSamurai.Core.Models;

namespace SyncSamurai.Core;

/// <summary>The copy of the app's default filters kept before they are replaced: a small readable JSON file.</summary>
public static class FiltersBackup
{
    public const string FolderName = "SyncSamurai-Pro_Filters_Backup";

    public static bool Same(FilterOptions a, FilterOptions b) =>
        JsonSerializer.Serialize(a, JobStore.Json) == JsonSerializer.Serialize(b, JobStore.Json);

    /// <summary>Writes the filters into the folder (made if needed) without ever replacing an earlier backup.</summary>
    /// <returns>The file written.</returns>
    public static string Save(FilterOptions filters, string folder, DateTime now)
    {
        if (string.IsNullOrWhiteSpace(folder) || !Path.IsPathFullyQualified(folder))
            throw new IOException("Please give the whole folder path, for example D:\\Backups.");
        Directory.CreateDirectory(folder);
        string stem = Path.Combine(folder, $"Default-filters_{now:yyyy-MM-dd_HH-mm-ss}");
        string file = stem + ".json";
        for (int n = 2; File.Exists(file); n++) file = $"{stem} ({n}).json";
        using var stream = new FileStream(file, FileMode.CreateNew);
        JsonSerializer.Serialize(stream, filters, JobStore.Json);
        return file;
    }
}
