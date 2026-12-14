using System.Text.Json;

namespace SyncSamurai.Protocol;

public sealed record BackupSetFolder(string Path, string VolumeLabel);

/// <summary>
/// The file a multi-target job leaves in each of its targets: where the files came from and every place they were
/// copied to, so that a restore can be set up from any one of them. The PC app and the device agents write the same.
/// </summary>
public sealed record BackupSet(string JobName, string JobId, DateTime WrittenUtc, string Computer,
    BackupSetFolder Source, List<BackupSetFolder> Targets, int ThisTarget)
{
    private const string Prefix = "SyncSamurai-backup-set.";
    private static readonly JsonSerializerOptions Indented = new() { WriteIndented = true, PropertyNameCaseInsensitive = true };

    public static string FileNameOf(string jobId) => Prefix + jobId[..Math.Min(8, jobId.Length)] + ".json";

    public static bool IsSetFile(string name) =>
        name.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase) && name.EndsWith(".json", StringComparison.OrdinalIgnoreCase);

    public string ToJson() => JsonSerializer.Serialize(this, Indented);

    public static BackupSet Parse(string json)
    {
        var set = JsonSerializer.Deserialize<BackupSet>(json, Indented);
        if (set?.Source is null || set.Targets is not { Count: > 0 }) throw new InvalidDataException("That isn't a backup set file.");
        return set;
    }

    public static BackupSet Read(string file) => Parse(File.ReadAllText(file));

    /// <summary>"E:" drives have a name the user gave them; "" elsewhere or when it isn't plugged in.</summary>
    public static BackupSetFolder Describe(string path)
    {
        string label = "";
        try
        {
            string? root = System.IO.Path.GetPathRoot(path);
            if (OperatingSystem.IsWindows() && root is { Length: 3 } && root[1] == ':') label = new DriveInfo(root).VolumeLabel;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { }
        return new BackupSetFolder(path, label);
    }
}
