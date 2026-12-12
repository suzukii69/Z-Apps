using System.Text.Json;
using System.Text.Json.Serialization;
using SyncSamurai.Core.Models;

namespace SyncSamurai.Core;

/// <summary>Jobs are plain JSON files (one per job), so they're easy to back up, export, import and hand-edit.</summary>
public sealed class JobStore
{
    public static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
    };

    private readonly string _dir;

    public JobStore(AppPaths paths)
    {
        _dir = paths.JobsDir;
    }

    public IReadOnlyList<JobDefinition> List()
    {
        if (!Directory.Exists(_dir)) return Array.Empty<JobDefinition>();
        return Directory.EnumerateFiles(_dir, "*.json")
            .Select(f =>
            {
                var j = JsonSerializer.Deserialize<JobDefinition>(File.ReadAllText(f), Json);
                if (j is not null && j.CreatedUtc is null) j.CreatedUtc = File.GetCreationTimeUtc(f);
                return j;
            })
            .Where(j => j is not null)
            .Select(j => j!)
            .OrderBy(j => j.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public JobDefinition? Find(string name) =>
        List().FirstOrDefault(j => j.Name.Equals(name, StringComparison.OrdinalIgnoreCase));

    public void Save(JobDefinition job)
    {
        if (string.IsNullOrWhiteSpace(job.Name)) throw new ArgumentException("Job name is required.");
        Directory.CreateDirectory(_dir);
        job.CreatedUtc ??= DateTime.UtcNow;
        string path = PathFor(job.Name);
        string tmp = path + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(job, Json));
        File.Move(tmp, path, overwrite: true);
    }

    public bool Delete(string name)
    {
        string path = PathFor(name);
        if (!File.Exists(path)) return false;
        File.Delete(path);
        return true;
    }

    /// <summary>True if a job has this name, or a name that would be saved to the same file.</summary>
    public bool NameTaken(string name) => File.Exists(PathFor(name)) || Find(name) is not null;

    /// <summary>The name itself if it's free, otherwise "name (2)", "name (3)", ...</summary>
    public string UniqueName(string name)
    {
        if (!NameTaken(name)) return name;
        for (int n = 2; ; n++)
            if (!NameTaken($"{name} ({n})")) return $"{name} ({n})";
    }

    private string PathFor(string name) => Path.Combine(_dir, SafeFileName(name) + ".json");

    public static string SafeFileName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        return new string(name.Select(c => invalid.Contains(c) ? '_' : c).ToArray()).Trim();
    }
}
