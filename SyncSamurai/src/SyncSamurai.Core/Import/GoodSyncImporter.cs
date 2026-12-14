using System.Text.RegularExpressions;
using SyncSamurai.Core.Models;

namespace SyncSamurai.Core.Import;

/// <summary>What to do when an imported job's name is already used.</summary>
public enum ExistingJobChoice { KeepBoth, Skip, Replace }

public sealed class GoodSyncImportOptions
{
    /// <summary>Add GoodSync's global exclude list (Program Options → Filters) to every job, as GoodSync applies it.</summary>
    public bool MergeGlobalFilters { get; set; } = true;

    /// <summary>
    /// Turn on the jobs' automatic runs straight away. Off by default: the triggers are copied but stay paused, so
    /// GoodSync and SyncSamurai don't both run the same job until you switch GoodSync's copy off.
    /// </summary>
    public bool EnableAutomation { get; set; }
}

/// <summary>One GoodSync job and what became of it.</summary>
public sealed class GoodSyncImportedJob
{
    public string SourceName { get; init; } = "";

    /// <summary>The converted job, or null when it can't be imported (see <see cref="SkipReason"/>).</summary>
    public JobDefinition? Job { get; set; }

    public string? SkipReason { get; set; }

    /// <summary>Things that were changed, guessed or left out while converting.</summary>
    public List<string> Notes { get; } = new();

    public bool CanImport => Job is not null;

    /// <summary>GoodSync's "Limit changes" safety check was off for this job.</summary>
    public bool ChangeLimitWasOff { get; set; }
}

public sealed class GoodSyncImportResult
{
    public List<GoodSyncImportedJob> Jobs { get; } = new();

    /// <summary>Notes that apply to the whole file.</summary>
    public List<string> Notes { get; } = new();

    public int Importable => Jobs.Count(j => j.CanImport);
}

/// <summary>
/// Converts jobs exported from GoodSync (Tools → Export All Jobs / Export Selected Jobs, a .tix file) into SyncSamurai jobs.
/// Passwords are never imported: Windows signs in to network shares with your own saved credentials.
/// </summary>
public static class GoodSyncImporter
{
    public static GoodSyncImportResult Load(string path, GoodSyncImportOptions? options = null) =>
        Convert(File.ReadAllText(path), options);

    public static GoodSyncImportResult Convert(string text, GoodSyncImportOptions? options = null)
    {
        options ??= new GoodSyncImportOptions();
        var root = GoodSyncFile.Parse(text);
        var result = new GoodSyncImportResult();

        var prog = root.Obj("ProgOptions");
        var globalExclude = prog?.Obj("GlobalFilterExcluded")?.Strings("Matches").ToList() ?? new List<string>();
        var globalInclude = prog?.Obj("GlobalFilterIncluded")?.Strings("Matches").ToList() ?? new List<string>();
        if (!options.MergeGlobalFilters) { globalExclude.Clear(); globalInclude.Clear(); }
        else if (globalExclude.Count + globalInclude.Count > 0)
            result.Notes.Add($"GoodSync's global filters ({globalExclude.Count + globalInclude.Count} masks) were added to every job.");

        var jobs = root.Objects("Jobs").Where(o => o.Tag.Equals("Job", StringComparison.OrdinalIgnoreCase)).ToList();
        if (jobs.Count == 0) result.Notes.Add("The file has no jobs in it.");

        foreach (var gs in jobs)
            result.Jobs.Add(ConvertJob(gs, globalInclude, globalExclude, options));

        if (result.Jobs.Any(j => j.CanImport))
        {
            result.Notes.Add("Saved passwords are not imported. Network shares are opened with the Windows sign-in you use for them.");
            int noLimit = result.Jobs.Count(j => j.CanImport && j.ChangeLimitWasOff);
            if (noLimit > 0)
                result.Notes.Add($"{noLimit} job(s) had GoodSync's change limit off. SyncSamurai Pro keeps its own safety stop " +
                                 "(no run deletes more than half the files without your OK); change it in Job Options if you need to.");
            if (!options.EnableAutomation && result.Jobs.Any(j => j.Job?.Automation.HasAnyTrigger == true))
                result.Notes.Add("Automatic runs were copied but left switched off, so GoodSync and SyncSamurai Pro don't run the same job at once. " +
                                 "Turn them on in each job's options once GoodSync's copy is off.");
        }
        return result;
    }

    /// <summary>
    /// Saves the chosen jobs. A job whose name is already used is skipped, replaced (keeping the existing job's
    /// id, so its saved state carries on) or saved under "name (2)", as <paramref name="existing"/> says.
    /// Returns each job with the name it was saved under, or null if it was skipped.
    /// </summary>
    public static List<(GoodSyncImportedJob Item, string? SavedAs)> Save(JobStore store, IEnumerable<GoodSyncImportedJob> items,
        ExistingJobChoice existing = ExistingJobChoice.KeepBoth)
    {
        var done = new List<(GoodSyncImportedJob, string?)>();
        foreach (var item in items)
        {
            if (item.Job is not { } job) { done.Add((item, null)); continue; }
            var old = store.Find(job.Name);
            if (old is not null || store.NameTaken(job.Name))
            {
                switch (existing)
                {
                    case ExistingJobChoice.Skip: done.Add((item, null)); continue;
                    case ExistingJobChoice.Replace when old is not null: job.Id = old.Id; break;
                    default: job.Name = store.UniqueName(job.Name); break;
                }
            }
            store.Save(job);
            done.Add((item, job.Name));
        }
        return done;
    }

    // Settings that have no meaning for SyncSamurai (or that it always does its own way).
    private static readonly HashSet<string> Ignored = new(StringComparer.OrdinalIgnoreCase)
    {
        "Name", "Side1", "Side2", "SideOptions1", "SideOptions2", "TimeStamp", "Filters", "Schedule",
        "Direction", "SavePreviousVersion", "SaveDaysPreviousVersion", "CleanupPreviousVersion",
        "SavePastVersions", "SaveDaysPastVersions", "CleanupPastVersions", "PropagateDeletions",
        "DeleteSourceAfterCopy", "WorkerThreads", "ReconnectSeconds", "CreateFolderIfNotFound", "LimitChanges",
        "CopyCreateTime", "ShutdownAfterRun", "UberUnlockedUpload", "LinksOption", "AutoResolveConflicts",
        "RenameLosingFile", "AutoStartDelay", "OnFileChangeDelay", "OnStartAction", "OnFolderConnectAction",
        "OnFileChangeAction", "OnLogoutAction", "OnTimerAction",
        // GoodSync-only mechanics that SyncSamurai handles its own way:
        "WaitForLocks", "UseTmpDestFile", "ShowFiles", "CopyAttrs", "CopyExtendedAttrs", "DeleteEmptyFoldersMove",
        "SyncParallelThreads", "Group", "GroupName",
    };

    private static GoodSyncImportedJob ConvertJob(GsObject gs, List<string> globalInclude, List<string> globalExclude,
        GoodSyncImportOptions options)
    {
        string name = (gs.Str("Name") ?? "").Trim();
        var item = new GoodSyncImportedJob { SourceName = name };
        if (name.Length == 0) { item.SkipReason = "The job has no name."; return item; }

        var left = SidePath(gs.Obj("Side1"), out string? leftWhy);
        var right = SidePath(gs.Obj("Side2"), out string? rightWhy);
        if (left is null || right is null)
        {
            var why = new List<string>();
            if (left is null) why.Add("Left side: " + leftWhy + ".");
            if (right is null) why.Add("Right side: " + rightWhy + ".");
            item.SkipReason = string.Join(" ", why);
            return item;
        }

        var job = new JobDefinition { Name = name, LeftPath = left, RightPath = right };
        var notes = item.Notes;

        job.Direction = gs.Int("Direction") switch
        {
            1 => SyncDirection.LeftToRight,
            2 => SyncDirection.RightToLeft,
            _ => SyncDirection.TwoWay,
        };

        job.PropagateDeletes = gs.Bool("PropagateDeletions", true);
        if (gs.Bool("DeleteSourceAfterCopy", false))
        {
            if (job.Direction == SyncDirection.TwoWay) notes.Add("\"Delete source after copy\" only works one way in SyncSamurai Pro, so it was left off.");
            else job.MoveMode = true;
        }

        // GoodSync "Recycle Bin" (_gsdata_\_saved) → SyncSamurai Recycle; "Save previous versions" → History.
        job.UseRecycle = gs.Bool("SavePreviousVersion", true);
        job.RecycleKeepDays = gs.Bool("CleanupPreviousVersion", true) ? gs.Int("SaveDaysPreviousVersion") ?? 30 : 0;
        job.UseHistory = gs.Bool("SavePastVersions", false);
        job.HistoryKeepDays = gs.Bool("CleanupPastVersions", false) ? gs.Int("SaveDaysPastVersions") ?? 30 : 0;
        if (!job.UseRecycle && !job.UseHistory)
            notes.Add("GoodSync kept no copies of deleted or replaced files for this job, so neither does the import. Consider turning Recycle on.");

        if (gs.Int("WorkerThreads") is int threads) job.ParallelCopies = Math.Clamp(threads, 1, 16);
        if (gs.Int("ReconnectSeconds") is int rs) job.ReconnectSeconds = Math.Clamp(rs, 0, 3600);
        job.CreateMissingFolders = gs.Bool("CreateFolderIfNotFound", false);
        job.CopyCreationTime = gs.Bool("CopyCreateTime", true);
        job.ShutdownWhenDone = gs.Bool("ShutdownAfterRun", false);
        job.CopyLockedFiles = gs.Bool("UberUnlockedUpload", false);
        job.RenameConflictLoser = gs.Bool("RenameLosingFile", true);
        item.ChangeLimitWasOff = !gs.Bool("LimitChanges", true);

        job.Links = gs.Int("LinksOption") switch
        {
            1 => LinkHandling.CopyLink,
            2 => LinkHandling.Follow,
            _ => LinkHandling.Skip,
        };

        ConvertConflicts(gs, job, notes);

        ConvertFilters(gs, job, globalInclude, globalExclude, notes);
        ConvertAutomation(gs, job.Automation, options.EnableAutomation, notes);

        var unknown = gs.Values.Keys.Where(k => !Ignored.Contains(k)).OrderBy(k => k).ToList();
        if (unknown.Count > 0) notes.Add("GoodSync settings not carried over: " + string.Join(", ", unknown) + ".");

        var distinct = notes.Distinct().ToList();
        notes.Clear();
        notes.AddRange(distinct);
        item.Job = job;
        return item;
    }

    private static void ConvertConflicts(GsObject gs, JobDefinition job, List<string> notes)
    {
        switch (gs.Int("AutoResolveConflicts"))
        {
            case null or 0: job.Conflicts = ConflictPolicy.Skip; break;
            case 3: job.Conflicts = ConflictPolicy.NewerWins; break;
            default:
                job.Conflicts = ConflictPolicy.Skip;
                if (job.Direction == SyncDirection.TwoWay)
                    notes.Add($"GoodSync's conflict setting ({gs.Int("AutoResolveConflicts")}) has no exact match, so conflicts are left for you to decide.");
                break;
        }
    }

    private static void ConvertFilters(GsObject gs, JobDefinition job, List<string> globalInclude, List<string> globalExclude, List<string> notes)
    {
        // Filters. GoodSync never skips temp files by default, so neither does the imported job.
        job.Filters.ExcludeTemp = false;
        var filters = gs.Obj("Filters");
        foreach (string m in filters?.Obj("Included")?.Strings("Matches") ?? Enumerable.Empty<string>()) AddMask(job.Filters.Include, m, include: true, job, notes);
        foreach (string m in filters?.Obj("Excluded")?.Strings("Matches") ?? Enumerable.Empty<string>()) AddMask(job.Filters.Exclude, m, include: false, job, notes);
        // Global masks that name a folder outside this job simply don't apply to it, as in GoodSync.
        foreach (string m in globalInclude) AddMask(job.Filters.Include, m, include: true, job, null);
        foreach (string m in globalExclude) AddMask(job.Filters.Exclude, m, include: false, job, null);
    }

    private static void ConvertAutomation(GsObject gs, AutomationOptions a, bool enabled, List<string> notes)
    {
        a.Enabled = enabled;
        if (gs.Int("OnStartAction") is > 0)
        {
            a.OnAppStart = true;
            a.StartDelaySeconds = Math.Max(0, gs.Int("AutoStartDelay") ?? 0);
        }
        if (gs.Int("OnFolderConnectAction") is > 0) a.OnDriveConnect = true;
        if (gs.Int("OnLogoutAction") is > 0) a.OnLogoff = true;
        if (gs.Int("OnFileChangeAction") is > 0)
        {
            a.OnFileChange = true;
            a.FileChangeDelaySeconds = Math.Max(1, gs.Int("OnFileChangeDelay") ?? 30);
        }
        foreach (string key in new[] { "OnStartAction", "OnFolderConnectAction", "OnLogoutAction", "OnFileChangeAction", "OnTimerAction" })
            if (gs.Int(key) == 1)
                notes.Add($"GoodSync's {Friendly(key)} trigger only analyzed; SyncSamurai Pro's automatic runs always analyze and then sync.");

        if (gs.Int("OnTimerAction") is > 0) ConvertSchedule(gs.Obj("Schedule"), a, notes);
    }

    private static string Friendly(string key) => key switch
    {
        "OnStartAction" => "\"when GoodSync starts\"",
        "OnFolderConnectAction" => "\"when the folder is connected\"",
        "OnLogoutAction" => "\"on log off\"",
        "OnFileChangeAction" => "\"on file change\"",
        _ => "\"on schedule\"",
    };

    // ---------- Sides ----------

    private static readonly Regex HostSuffix = new(@"-n\d+$", RegexOptions.IgnoreCase);

    /// <summary>Turns a GoodSync side (account + folder) into a SyncSamurai path, or null with the reason.</summary>
    internal static string? SidePath(GsObject? side, out string? why)
    {
        why = null;
        if (side is null) { why = "missing"; return null; }
        string acct = side.Str("AcctKey") ?? "";
        if (string.IsNullOrEmpty(side.Str("ServerDir")) && (acct.Length == 0 || acct.StartsWith("file:", StringComparison.OrdinalIgnoreCase)))
        { why = "no folder is set in GoodSync"; return null; }
        string dir = (side.Str("ServerDir") ?? "").Replace('\\', '/');
        int colon = acct.IndexOf("://", StringComparison.Ordinal);
        string scheme = colon > 0 ? acct[..colon].ToLowerInvariant() : "";
        string authority = colon > 0 ? acct[(colon + 3)..] : "";

        switch (scheme)
        {
            case "file":
            {
                string d = dir.TrimStart('/');
                if (d.StartsWith('=')) // "=LABEL:/sub" – a drive found by its volume label
                {
                    int c = d.IndexOf(':');
                    if (c < 2) { why = $"can't read the folder \"{dir}\""; return null; }
                    string label = d[1..c];
                    string rest = d[(c + 1)..].Trim('/');
                    return $"[{label}]:\\" + rest.Replace('/', '\\');
                }
                if (d.Length >= 2 && char.IsLetter(d[0]) && d[1] == ':')
                {
                    string rest = d[2..].Trim('/');
                    return char.ToUpperInvariant(d[0]) + ":\\" + rest.Replace('/', '\\');
                }
                if (d.StartsWith("/") || dir.StartsWith("//")) // UNC written as a file path
                {
                    string unc = dir.TrimStart('/');
                    if (unc.Contains('/')) return @"\\" + unc.Replace('/', '\\').TrimEnd('\\');
                }
                why = $"can't read the folder \"{dir}\"";
                return null;
            }
            case "smb":
            case "smbd":
            {
                string host = authority;
                int at = host.LastIndexOf('@');
                if (at >= 0) host = host[(at + 1)..];
                host = HostSuffix.Replace(host.Trim('\\', '/'), "");
                var parts = dir.Split('/', StringSplitOptions.RemoveEmptyEntries).ToList();
                if (host.Length == 0)
                {
                    if (parts.Count == 0) { why = "no network computer or share given"; return null; }
                    host = parts[0];
                    parts.RemoveAt(0);
                }
                if (parts.Count == 0) { why = $"no shared folder on \\\\{host} given"; return null; }
                return @"\\" + host + @"\" + string.Join('\\', parts);
            }
            case "mtp":
                why = "it's a phone connected over USB (MTP). SyncSamurai Pro backs up phones with the Android agent instead (Devices in the app)";
                return null;
            default:
                why = $"\"{(scheme.Length > 0 ? scheme : acct)}\" locations (cloud or FTP accounts) aren't supported";
                return null;
        }
    }

    // ---------- Filters ----------

    private static readonly Regex DriveAbs = new(@"^[A-Za-z]:/", RegexOptions.CultureInvariant);

    private static void AddMask(List<string> target, string raw, bool include, JobDefinition job, List<string>? notes)
    {
        string m = raw.Trim();
        if (m.Length == 0) return;
        bool path = false;
        if (m.StartsWith("name ", StringComparison.OrdinalIgnoreCase)) m = m[5..].Trim();
        else if (m.StartsWith("path ", StringComparison.OrdinalIgnoreCase)) { m = m[5..].Trim(); path = true; }

        m = m.Replace('\\', '/');
        if (DriveAbs.IsMatch(m))
        {
            string? rel = RelativeToSide(m, job.LeftPath) ?? RelativeToSide(m, job.RightPath);
            if (rel is null)
            {
                notes?.Add($"Filter \"{raw}\" points outside both folders, so it was left out.");
                return;
            }
            m = rel;
        }
        if (path && !m.StartsWith('/')) m = "/" + m;

        bool anchored = m.TrimEnd('/').Contains('/');
        var add = new List<string>();
        if (include)
        {
            // SyncSamurai include rules apply to files, so "this folder" means "everything below it".
            if (anchored && !HasWildcard(m)) { add.Add(m.TrimEnd('/')); add.Add(m.TrimEnd('/') + "/**"); }
            else if (m.EndsWith('/')) add.Add("**/" + m.Trim('/') + "/**");
            else add.Add(m);
        }
        else add.Add(m);

        foreach (string p in add)
            if (!target.Contains(p, StringComparer.OrdinalIgnoreCase)) target.Add(p);
    }

    private static bool HasWildcard(string s) => s.IndexOfAny(new[] { '*', '?' }) >= 0;

    private static string? RelativeToSide(string mask, string side)
    {
        if (side.StartsWith(@"\\") || side.StartsWith('[')) return null;
        string root = side.Replace('\\', '/').TrimEnd('/') + "/";
        bool dirOnly = mask.EndsWith('/');
        string m = mask.TrimEnd('/') + "/";
        if (!m.StartsWith(root, StringComparison.OrdinalIgnoreCase)) return null;
        string rel = m[root.Length..].TrimEnd('/');
        if (rel.Length == 0) return null;
        return "/" + rel + (dirOnly ? "/" : "");
    }

    // ---------- Schedule ----------

    private static void ConvertSchedule(GsObject? s, AutomationOptions a, List<string> notes)
    {
        if (s is null) { notes.Add("GoodSync's schedule was empty, so no timed runs were set."); return; }
        var minutes = Expand(s.Obj("Minute"), 0, 59);
        var hours = Expand(s.Obj("Hour"), 0, 23);
        var days = Expand(s.Obj("DayOfWeek"), 0, 6);
        var dom = Expand(s.Obj("DayOfMonth"), 1, 31);
        var months = Expand(s.Obj("Month"), 1, 12);

        if (dom.Count < 31 || months.Count < 12)
        {
            notes.Add("GoodSync's schedule uses particular dates or months, which SyncSamurai Pro can't express. No timed runs were set; check the job's options.");
            return;
        }
        if (hours.Count == 24 && minutes.Count == 1)
        {
            a.Every = 60;
            if (minutes[0] != 0) notes.Add($"GoodSync ran this hourly at :{minutes[0]:00}; SyncSamurai Pro runs it every 60 minutes.");
            return;
        }
        var times = hours.SelectMany(h => minutes.Select(m => $"{h:00}:{m:00}")).ToList();
        if (times.Count > 48)
        {
            a.Every = Math.Max(1, 24 * 60 / times.Count);
            notes.Add($"GoodSync's schedule had {times.Count} times a day; it became every {a.Every} minutes.");
            return;
        }
        a.DailyTimes = times;
        a.Days = days.Count == 7 ? new List<DayOfWeek>() : days.Select(d => (DayOfWeek)d).ToList();
    }

    /// <summary>A GoodSync RangeList (from/to/step ranges) as a sorted list of values; missing = every value.</summary>
    private static List<int> Expand(GsObject? rangeList, int min, int max)
    {
        var set = new SortedSet<int>();
        foreach (var r in rangeList?.Objects("ObjList") ?? Enumerable.Empty<GsObject>())
        {
            int from = r.Int("from") ?? min, to = r.Int("to") ?? max, step = Math.Max(1, r.Int("step") ?? 1);
            for (int v = Math.Max(min, from); v <= Math.Min(max, to); v += step) set.Add(v);
        }
        if (set.Count == 0) for (int v = min; v <= max; v++) set.Add(v);
        return set.ToList();
    }
}
