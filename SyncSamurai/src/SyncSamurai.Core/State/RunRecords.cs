using System.Collections.Concurrent;
using System.IO.Compression;
using System.Text.Json;
using System.Text.Json.Serialization;
using SyncSamurai.Core.Execution;
using SyncSamurai.Core.Models;
using SyncSamurai.Core.Planning;

namespace SyncSamurai.Core.State;

/// <summary>How a job's latest check or run ended.</summary>
public enum JobPhase { Never, Analyzed, InSync, Synced, SyncedWithProblems, Stopped, NotConnected, SafetyStop, Failed }

/// <summary>The short story of a job's latest run, shown in the job list and the All Jobs overview.</summary>
public sealed class JobStatus
{
    public JobPhase Phase { get; set; }
    public DateTime WhenUtc { get; set; }
    public string Summary { get; set; } = "";
    public int Changes { get; set; }
    public int Conflicts { get; set; }
    public int Done { get; set; }
    public int Failed { get; set; }
    public int Skipped { get; set; }

    /// <summary>When the saved per-file results were written (null: none).</summary>
    public DateTime? ItemsUtc { get; set; }

    /// <summary>The saved per-file results came from a sync, or from a check that found nothing to do.</summary>
    public bool ItemsSettled { get; set; }
}

/// <summary>One path in a job's saved results: both sides, what was planned for it and how that went.</summary>
public sealed class RecordItem
{
    public string P { get; set; } = "";
    public bool D { get; set; }
    public long? LS { get; set; }
    public long LT { get; set; }
    public long? RS { get; set; }
    public long RT { get; set; }
    public ActionKind? K { get; set; }
    public Side T { get; set; }
    public string? From { get; set; }
    public string? Why { get; set; }
    public string? Conflict { get; set; }
    public bool Same { get; set; }
    public ActionOutcome? O { get; set; }
    public string? M { get; set; }
}

/// <summary>
/// Keeps each job's latest status and per-file results in "results\" in the data folder, so they can be looked at again
/// after the app was closed, whoever ran the job (this app, the command line or the background service).
/// Writing them never makes a run fail.
/// </summary>
public static class RunRecords
{
    private static readonly JsonSerializerOptions Json = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingDefault,
        Converters = { new JsonStringEnumConverter() },
    };

    private static string Folder(AppPaths paths) => Path.Combine(paths.DataDir, "results");
    private static string StatusFile(AppPaths paths, string jobId) => Path.Combine(Folder(paths), JobStore.SafeFileName(jobId) + ".status.json");
    private static string ItemsFile(AppPaths paths, string jobId) => Path.Combine(Folder(paths), JobStore.SafeFileName(jobId) + ".items.gz");

    /// <summary>Changes whenever the status is written again; cheap enough to poll.</summary>
    public static DateTime Stamp(AppPaths paths, string jobId)
    {
        try { return File.GetLastWriteTimeUtc(StatusFile(paths, jobId)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return default; }
    }

    public static JobStatus? LoadStatus(AppPaths paths, string jobId)
    {
        try { return JsonSerializer.Deserialize<JobStatus>(File.ReadAllText(StatusFile(paths, jobId)), Json); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { return null; }
    }

    public static List<RecordItem> LoadItems(AppPaths paths, string jobId)
    {
        try
        {
            using var file = File.OpenRead(ItemsFile(paths, jobId));
            using var zip = new GZipStream(file, CompressionMode.Decompress);
            return JsonSerializer.Deserialize<List<RecordItem>>(zip, Json) ?? new();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidDataException) { return new(); }
    }

    public static void Delete(AppPaths paths, string jobId)
    {
        foreach (var f in new[] { StatusFile(paths, jobId), ItemsFile(paths, jobId) })
        {
            try { File.Delete(f); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* not important */ }
        }
    }

    /// <summary>A run that never got as far as a plan (a folder is missing, an error). The last results are kept.</summary>
    public static void Note(AppPaths paths, JobDefinition job, JobPhase phase, string summary)
    {
        var old = LoadStatus(paths, job.Id);
        SaveStatus(paths, job.Id, new JobStatus
        {
            Phase = phase, WhenUtc = DateTime.UtcNow, Summary = summary,
            ItemsUtc = old?.ItemsUtc, ItemsSettled = old?.ItemsSettled ?? false,
        });
    }

    public static void Analyzed(AppPaths paths, AnalysisResult analysis)
    {
        var plan = analysis.Plan;
        var old = LoadStatus(paths, analysis.Job.Id);
        bool quiet = plan.SafetyBlock is null && plan.Actions.Count == 0 && plan.Conflicts.Count == 0;
        var status = new JobStatus
        {
            Phase = plan.SafetyBlock is not null ? JobPhase.SafetyStop : quiet ? JobPhase.InSync : JobPhase.Analyzed,
            WhenUtc = DateTime.UtcNow,
            Summary = plan.SafetyBlock ?? (quiet ? "Both sides are in sync" : $"{plan.Actions.Count:N0} to do, {plan.Conflicts.Count:N0} conflicts"),
            Changes = plan.Actions.Count,
            Conflicts = plan.Conflicts.Count,
            ItemsUtc = old?.ItemsUtc,
            ItemsSettled = old?.ItemsSettled ?? false,
        };
        // A later check that finds nothing keeps the list of what the last sync did.
        if (!(quiet && old is { ItemsSettled: true, ItemsUtc: not null }))
        {
            if (SaveItems(paths, analysis, null)) { status.ItemsUtc = status.WhenUtc; status.ItemsSettled = quiet; }
        }
        SaveStatus(paths, analysis.Job.Id, status);
    }

    public static void Synced(AppPaths paths, AnalysisResult analysis, SyncResult result,
        ConcurrentDictionary<SyncAction, (ActionOutcome Outcome, string? Message)> outcomes)
    {
        var plan = analysis.Plan;
        var old = LoadStatus(paths, analysis.Job.Id);
        int done = outcomes.Values.Count(o => o.Outcome == ActionOutcome.Done);
        bool problems = result.Errors > 0 || result.Skipped > 0 || result.ConnectionLost is not null;
        var status = new JobStatus
        {
            Phase = result.Cancelled ? JobPhase.Stopped : problems ? JobPhase.SyncedWithProblems : JobPhase.Synced,
            WhenUtc = DateTime.UtcNow,
            Summary = $"{result.Copied:N0} copied, {result.Moved:N0} renamed, {result.Deleted:N0} deleted, " +
                      $"{result.Skipped:N0} skipped, {result.Errors:N0} errors" + (result.ConnectionLost is not null ? " (connection lost)" : ""),
            Changes = plan.Actions.Count,
            Conflicts = plan.Conflicts.Count,
            Done = done,
            Failed = result.Errors,
            Skipped = result.Skipped,
            ItemsUtc = old?.ItemsUtc,
            ItemsSettled = old?.ItemsSettled ?? false,
        };
        // Nothing to do (only bookkeeping): keep the list of what the last real sync did.
        if (!(plan.Actions.Count == 0 && plan.Conflicts.Count == 0 && old is { ItemsSettled: true, ItemsUtc: not null }))
        {
            if (SaveItems(paths, analysis, outcomes)) { status.ItemsUtc = status.WhenUtc; status.ItemsSettled = true; }
        }
        SaveStatus(paths, analysis.Job.Id, status);
    }

    public static List<RecordItem> Build(AnalysisResult analysis,
        ConcurrentDictionary<SyncAction, (ActionOutcome Outcome, string? Message)>? outcomes)
    {
        var plan = analysis.Plan;
        var byPath = new Dictionary<string, SyncAction>(StringComparer.OrdinalIgnoreCase);
        foreach (var a in plan.Actions) byPath[a.RelPath] = a;
        var movedAway = plan.Actions.Where(a => a.FromRelPath is not null)
            .GroupBy(a => a.FromRelPath!, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
        var conflicts = plan.Conflicts.GroupBy(c => c.RelPath, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First().Reason, StringComparer.OrdinalIgnoreCase);
        var inSync = new HashSet<string>(plan.RecordInSync.Select(r => r.RelPath), StringComparer.OrdinalIgnoreCase);

        var all = new HashSet<string>(analysis.Left.Entries.Keys, StringComparer.OrdinalIgnoreCase);
        all.UnionWith(analysis.Right.Entries.Keys);
        var items = new List<RecordItem>(all.Count);
        foreach (var path in all)
        {
            analysis.Left.Entries.TryGetValue(path, out var l);
            analysis.Right.Entries.TryGetValue(path, out var r);
            var item = new RecordItem
            {
                P = path,
                D = (l ?? r)?.IsDir ?? false,
                LS = l?.Size, LT = l?.MtimeTicksUtc ?? 0,
                RS = r?.Size, RT = r?.MtimeTicksUtc ?? 0,
                Conflict = conflicts.GetValueOrDefault(path),
                Same = inSync.Contains(path),
            };
            if (byPath.TryGetValue(path, out var action))
            {
                item.K = action.Kind;
                item.T = action.Target;
                item.From = action.FromRelPath;
                item.Why = action.Reason;
            }
            // The old name of a renamed file carries the same outcome as the rename.
            var outcomeOf = action ?? movedAway.GetValueOrDefault(path);
            if (outcomes is not null && outcomeOf is not null && outcomes.TryGetValue(outcomeOf, out var o))
            {
                item.O = o.Outcome;
                item.M = o.Message;
            }
            items.Add(item);
        }
        return items;
    }

    private static bool SaveItems(AppPaths paths, AnalysisResult analysis,
        ConcurrentDictionary<SyncAction, (ActionOutcome Outcome, string? Message)>? outcomes)
    {
        try
        {
            var items = Build(analysis, outcomes);
            Replace(ItemsFile(paths, analysis.Job.Id), stream =>
            {
                using var zip = new GZipStream(stream, CompressionLevel.Fastest);
                JsonSerializer.Serialize(zip, items, Json);
            });
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    private static void SaveStatus(AppPaths paths, string jobId, JobStatus status)
    {
        try { Replace(StatusFile(paths, jobId), stream => JsonSerializer.Serialize(stream, status, Json)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* only the on-screen history is lost */ }
    }

    private static void Replace(string file, Action<Stream> write)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        string tmp = file + "." + Environment.ProcessId + "." + Environment.CurrentManagedThreadId + ".tmp";
        using (var stream = File.Create(tmp)) write(stream);
        File.Move(tmp, file, overwrite: true);
    }
}
