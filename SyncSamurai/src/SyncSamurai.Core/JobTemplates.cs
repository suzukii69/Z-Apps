using System.Text.Json;
using SyncSamurai.Core.Models;

namespace SyncSamurai.Core;

/// <summary>
/// "Save as Template": a job's options kept under a name, to start new jobs from. A template has no folders, no
/// saved password, and its automatic runs are switched off so that a new job never starts before it is looked at.
/// </summary>
public static class JobTemplates
{
    public static string DirOf(AppPaths paths) => Path.Combine(paths.DataDir, "templates");

    public static IReadOnlyList<string> Names(AppPaths paths)
    {
        string dir = DirOf(paths);
        if (!Directory.Exists(dir)) return Array.Empty<string>();
        return Directory.EnumerateFiles(dir, "*.json").Select(f => Path.GetFileNameWithoutExtension(f))
            .OrderBy(n => n, StringComparer.OrdinalIgnoreCase).ToList();
    }

    public static bool Exists(AppPaths paths, string name) => File.Exists(PathFor(paths, name));

    public static void Save(AppPaths paths, string name, JobDefinition job)
    {
        var t = Copy(job);
        t.Name = name;
        t.Id = "";
        t.LeftPath = t.RightPath = "";
        t.Group = "";
        t.CreatedUtc = null;
        t.Vault.ProtectedPassword = null;
        t.Automation.Enabled = false;
        Directory.CreateDirectory(DirOf(paths));
        File.WriteAllText(PathFor(paths, name), JsonSerializer.Serialize(t, JobStore.Json));
    }

    /// <summary>A new job with the template's options, keeping the given job's name, folders, type and identity.</summary>
    public static JobDefinition Apply(AppPaths paths, string template, JobDefinition into)
    {
        var job = JsonSerializer.Deserialize<JobDefinition>(File.ReadAllText(PathFor(paths, template)), JobStore.Json)
                  ?? throw new InvalidDataException("The template is empty.");
        job.Id = into.Id;
        job.Name = into.Name;
        job.LeftPath = into.LeftPath;
        job.RightPath = into.RightPath;
        job.Direction = into.Direction;
        return job;
    }

    public static void Delete(AppPaths paths, string name)
    {
        string file = PathFor(paths, name);
        if (File.Exists(file)) File.Delete(file);
    }

    private static string PathFor(AppPaths paths, string name) => Path.Combine(DirOf(paths), JobStore.SafeFileName(name) + ".json");

    private static JobDefinition Copy(JobDefinition j) =>
        JsonSerializer.Deserialize<JobDefinition>(JsonSerializer.Serialize(j, JobStore.Json), JobStore.Json)!;
}
