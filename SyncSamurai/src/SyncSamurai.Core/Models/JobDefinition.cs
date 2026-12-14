namespace SyncSamurai.Core.Models;

/// <summary>Which way changes flow between the two sides of a job.</summary>
public enum SyncDirection
{
    /// <summary>Changes on either side are copied to the other.</summary>
    TwoWay,
    /// <summary>Backup: Left is the source, Right is the copy.</summary>
    LeftToRight,
    /// <summary>Backup: Right is the source, Left is the copy.</summary>
    RightToLeft,
}

/// <summary>What to do when a file changed on both sides since the last sync.</summary>
public enum ConflictPolicy
{
    /// <summary>Leave both files alone and report the conflict.</summary>
    Skip,
    /// <summary>The file with the newer modified time wins.</summary>
    NewerWins,
    LeftWins,
    RightWins,
}

public sealed class FilterOptions
{
    /// <summary>If non-empty, only files matching at least one pattern are synced.</summary>
    public List<string> Include { get; set; } = new();

    /// <summary>Files/folders matching any pattern are skipped. Trailing '/' = folders only.</summary>
    public List<string> Exclude { get; set; } = new();

    public bool ExcludeHidden { get; set; }

    /// <summary>Skip system files plus "$RECYCLE.BIN" and "System Volume Information".</summary>
    public bool ExcludeSystem { get; set; } = true;

    /// <summary>Skip temp files (*.tmp, ~$* Office lock files, Thumbs.db).</summary>
    public bool ExcludeTemp { get; set; } = true;

    /// <summary>Don't create folders that hold no files (after filtering).</summary>
    public bool ExcludeEmptyFolders { get; set; }

    /// <summary>Skip the "_gsdata_" folders GoodSync keeps in the folders it syncs (its history and old file versions).</summary>
    public bool ExcludeGoodSyncData { get; set; } = true;

    /// <summary>A separate copy (used for the "default filters" template that new jobs start from).</summary>
    public FilterOptions Clone() => new()
    {
        Include = new List<string>(Include), Exclude = new List<string>(Exclude),
        ExcludeHidden = ExcludeHidden, ExcludeSystem = ExcludeSystem, ExcludeTemp = ExcludeTemp,
        ExcludeEmptyFolders = ExcludeEmptyFolders, ExcludeGoodSyncData = ExcludeGoodSyncData,
    };

    /// <summary>Clutter that rarely belongs in a backup: macOS, NAS and sync-tool housekeeping folders and files.</summary>
    public static readonly string[] CommonJunk =
    {
        ".DS_Store", ".Spotlight-V100", ".Trashes", ".fseventsd", "@eaDir/", "#recycle/", "@Recycle/", "@Recently-Snapshot/",
        ".@__thumb/", ".stfolder/", ".stignore", "$AV_ASW/", ".cache/", "Thumbs.db", "desktop.ini",
    };
}

/// <summary>What to do with symbolic links and junctions.</summary>
public enum LinkHandling
{
    /// <summary>Leave them out (safest: following can loop or leave the job folder).</summary>
    Skip,
    /// <summary>Recreate the link itself on the other side (Windows needs Developer Mode or admin rights).</summary>
    CopyLink,
    /// <summary>Treat the link as the folder/file it points to (loops are detected and skipped).</summary>
    Follow,
}

/// <summary>Per-job override of the app's notification setting.</summary>
public enum NotifyChoice { AppDefault, Always, ProblemsOnly, Never }

/// <summary>Programs to run or e-mails to send before and after a run.</summary>
public sealed class HookOptions
{
    /// <summary>Command run before Analyze. A failing command (exit code not 0) stops the run if <see cref="StopIfBeforeFails"/>.</summary>
    public string BeforeRun { get; set; } = "";
    public bool StopIfBeforeFails { get; set; } = true;

    /// <summary>Command, or e-mail address(es), after the run. Prefixes: "errors:" only when something went wrong,
    /// "nowait:" don't wait for the program, "noattach:" no log attached to the e-mail.</summary>
    public string AfterRun { get; set; } = "";

    public bool HasAny => !string.IsNullOrWhiteSpace(BeforeRun) || !string.IsNullOrWhiteSpace(AfterRun);
}

/// <summary>
/// Stores the backup side as compressed and/or encrypted ".ssv" files (one per original file).
/// Only for one-way backups: the vault side is never read back into the source automatically.
/// </summary>
public sealed class VaultOptions
{
    public bool Compress { get; set; }
    public bool Encrypt { get; set; }

    /// <summary>The vault password, protected with Windows DPAPI for the current user (never stored in plain text).</summary>
    public string? ProtectedPassword { get; set; }

    public bool Enabled => Compress || Encrypt;
}

/// <summary>What the number in "run every …" counts.</summary>
public enum IntervalUnit { Seconds, Minutes, Hours }

/// <summary>When a job runs by itself (Analyze + Sync, unattended).</summary>
public sealed class AutomationOptions
{
    /// <summary>Master switch: nothing below happens unless this is on.</summary>
    public bool Enabled { get; set; }

    /// <summary>Run every N seconds, minutes or hours (0 = off), as <see cref="EveryUnit"/> says.</summary>
    public int Every { get; set; }
    public IntervalUnit EveryUnit { get; set; } = IntervalUnit.Minutes;

    /// <summary>Jobs saved by 1.1.0 and earlier only had minutes; they are read through this and not written back.</summary>
    public int EveryMinutes { set { if (value > 0) { Every = value; EveryUnit = IntervalUnit.Minutes; } } }

    /// <summary>The time between timed runs, or zero when there are none.</summary>
    public TimeSpan Interval() => Every <= 0 ? TimeSpan.Zero : EveryUnit switch
    {
        IntervalUnit.Seconds => TimeSpan.FromSeconds(Every),
        IntervalUnit.Hours => TimeSpan.FromHours(Every),
        _ => TimeSpan.FromMinutes(Every),
    };

    /// <summary>The longest interval each unit accepts: one week.</summary>
    public static int MaxEvery(IntervalUnit unit) => unit switch { IntervalUnit.Seconds => 604800, IntervalUnit.Hours => 168, _ => 10080 };

    /// <summary>"30 s", "15 min" or "2 h" (whole hours are shown as hours).</summary>
    public string EveryText() => EveryUnit switch
    {
        IntervalUnit.Seconds => $"{Every} s",
        IntervalUnit.Hours => $"{Every} h",
        _ => Every % 60 == 0 ? $"{Every / 60} h" : $"{Every} min",
    };

    /// <summary>Run at these local times, "HH:mm".</summary>
    public List<string> DailyTimes { get; set; } = new();

    /// <summary>Days the daily times apply to (empty = every day).</summary>
    public List<DayOfWeek> Days { get; set; } = new();

    /// <summary>Watch both folders and run after files change (and things go quiet).</summary>
    public bool OnFileChange { get; set; }
    public int FileChangeDelaySeconds { get; set; } = 30;

    /// <summary>Run when both folders become reachable (USB drive plugged in, NAS back online).</summary>
    public bool OnDriveConnect { get; set; }

    /// <summary>Run when SyncSamurai starts, after this many seconds (lets drives and the network come up).</summary>
    public bool OnAppStart { get; set; }
    public int StartDelaySeconds { get; set; }

    /// <summary>Run when the user signs out or shuts down (sign-out waits until the run finishes).</summary>
    public bool OnLogoff { get; set; }

    /// <summary>Wait this many seconds between Analyze and Sync (lets files that are still being written settle).</summary>
    public int WaitBeforeSyncSeconds { get; set; }

    public bool HasAnyTrigger =>
        Every > 0 || DailyTimes.Count > 0 || OnFileChange || OnDriveConnect || OnAppStart || OnLogoff;

    public string Describe()
    {
        if (!Enabled || !HasAnyTrigger) return "Manual";
        var parts = new List<string>();
        if (Every > 0) parts.Add("every " + EveryText());
        if (DailyTimes.Count > 0)
            parts.Add((Days.Count is 0 or 7 ? "daily " : string.Join("/", Days.Select(d => d.ToString()[..3])) + " ") + string.Join(", ", DailyTimes));
        if (OnFileChange) parts.Add("on change");
        if (OnDriveConnect) parts.Add("on connect");
        if (OnAppStart) parts.Add(StartDelaySeconds > 0 ? $"at start +{StartDelaySeconds}s" : "at start");
        if (OnLogoff) parts.Add("at sign-out");
        return string.Join(" · ", parts);
    }
}

public sealed class JobDefinition
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = "";

    /// <summary>The group the job is listed under in the job list ("" = none).</summary>
    public string Group { get; set; } = "";

    public string LeftPath { get; set; } = "";
    public string RightPath { get; set; } = "";

    /// <summary>A multi-target backup: further folders that, like RightPath, each get a copy of LeftPath.</summary>
    public List<string> ExtraTargets { get; set; } = new();

    /// <summary>
    /// Multi-target only. Set: the targets are filled in order, each taking what the one before it can't.
    /// Not set (and in jobs saved before 1.1.9): every target gets a full copy.
    /// </summary>
    public bool FillInOrder { get; set; }

    [System.Text.Json.Serialization.JsonIgnore]
    public bool IsMultiTarget => ExtraTargets.Count > 0;

    /// <summary>Set on the pieces of a fill-in-order run: which files belong on which target, and which piece this is.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public TargetLayout? Layout { get; set; }
    [System.Text.Json.Serialization.JsonIgnore]
    public int TargetIndex { get; set; }

    /// <summary>Where this piece's sync history is kept, when that isn't under the job's id.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string? StateKey { get; set; }

    /// <summary>Set on the one-target pieces a multi-target job runs as: the id of the whole job.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string? OwnerJobId { get; set; }

    public SyncDirection Direction { get; set; } = SyncDirection.TwoWay;

    /// <summary>Deleting a file on one side deletes it on the other (into the Recycle folder if enabled).</summary>
    public bool PropagateDeletes { get; set; } = true;

    /// <summary>Detect files that were moved/renamed and rename them on the other side instead of re-copying.</summary>
    public bool DetectMoves { get; set; } = true;

    /// <summary>When sizes match but times differ, compare SHA-256 hashes before deciding they differ.</summary>
    public bool CompareChecksums { get; set; }

    /// <summary>Modified times within this many seconds count as equal (FAT/exFAT and some NAS round to 2s).</summary>
    public int TimeToleranceSeconds { get; set; } = 2;

    public ConflictPolicy Conflicts { get; set; } = ConflictPolicy.Skip;

    /// <summary>On a resolved conflict, rename the losing file ("name (conflict ...).ext") instead of only saving it to History.</summary>
    public bool RenameConflictLoser { get; set; } = true;

    /// <summary>Deleted files go to "_ssync\Recycle" on the same side instead of being destroyed.</summary>
    public bool UseRecycle { get; set; } = true;
    public int RecycleKeepDays { get; set; } = 30;

    /// <summary>Overwritten files are saved to "_ssync\History" on the same side.</summary>
    public bool UseHistory { get; set; } = true;
    public int HistoryKeepDays { get; set; } = 30;

    /// <summary>After copying, re-read both files and compare SHA-256 hashes.</summary>
    public bool VerifyAfterCopy { get; set; }

    public bool CopyCreationTime { get; set; } = true;

    /// <summary>How many files are copied at the same time.</summary>
    public int ParallelCopies { get; set; } = 2;

    /// <summary>Refuse to sync if Analyze finds more than this many changes (0 = no limit).</summary>
    public int ChangeLimit { get; set; }

    /// <summary>Refuse to sync if more than this percentage of known files would be deleted (0 = no limit).</summary>
    public int MaxDeletePercent { get; set; } = 50;

    /// <summary>Refuse to sync if more than this percentage of known files would change (0 = no limit).</summary>
    public int MaxChangePercent { get; set; }

    // ---------- connection & space ----------

    /// <summary>If a NAS or USB drive drops out mid-sync, wait this long for it to come back before giving up.</summary>
    public int ReconnectSeconds { get; set; } = 120;

    /// <summary>Stop before syncing if a side doesn't have enough free space for the copies.</summary>
    public bool CheckFreeSpace { get; set; } = true;

    /// <summary>The job never leaves a target drive fuller than this, in percent (see <see cref="Protocol.StorageLimit"/>).</summary>
    public double MaxFillPercent { get; set; } = Protocol.StorageLimit.Default;

    /// <summary>Create a job folder that doesn't exist, but only if the folder it lives in does
    /// (so an unplugged drive or offline share is still reported, never "created" elsewhere).</summary>
    public bool CreateMissingFolders { get; set; }

    /// <summary>When the job was added (for sorting the job list). Older jobs get their file's date.</summary>
    public DateTime? CreatedUtc { get; set; }

    // ---------- locked files ----------

    /// <summary>Copy files that another program has open: first with shared reading, then from a
    /// Volume Shadow Copy snapshot (needs administrator rights or the background service).</summary>
    public bool CopyLockedFiles { get; set; } = true;

    /// <summary>Before falling back to the above, wait up to this many minutes for a locked file to be released.</summary>
    public int WaitForLocksMinutes { get; set; }

    /// <summary>Take a Volume Shadow Copy snapshot of local source drives before copying, so every file
    /// comes from the same moment in time (needs administrator rights or the background service).</summary>
    public bool SnapshotBeforeSync { get; set; }

    // ---------- one-way extras ----------

    /// <summary>Backups only: leave files that were changed or deleted in the backup alone instead of restoring them.</summary>
    public bool IgnoreDestinationChanges { get; set; }

    /// <summary>Backups only: after a file is copied and verified, delete it from the source (moves files).</summary>
    public bool MoveMode { get; set; }

    // ---------- copy fidelity ----------

    /// <summary>Copy NTFS permissions (and the owner, where Windows allows it).</summary>
    public bool CopyPermissions { get; set; }

    public LinkHandling Links { get; set; } = LinkHandling.Skip;

    // ---------- speed & time ----------

    /// <summary>Limit copying to this many KB per second for the whole job (0 = no limit).</summary>
    public int SpeedLimitKBps { get; set; }

    /// <summary>Stop the sync after this many minutes (0 = no limit). Finished work is kept.</summary>
    public int MaxRunMinutes { get; set; }

    // ---------- notifications & hooks ----------

    public NotifyChoice Notify { get; set; } = NotifyChoice.AppDefault;
    public HookOptions Hooks { get; set; } = new();

    /// <summary>Shut the computer down when an automatic run of this job finishes (with a chance to cancel).</summary>
    public bool ShutdownWhenDone { get; set; }

    public VaultOptions Vault { get; set; } = new();

    public FilterOptions Filters { get; set; } = new();

    public AutomationOptions Automation { get; set; } = new();

    public override string ToString() => $"{Name}: {LeftPath} -> {RightPath} ({Direction})";
}
