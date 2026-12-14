using System.IO;
using System.Text.Json;
using Microsoft.Win32;
using SyncSamurai.Core;

namespace SyncSamurai.App.Infrastructure;

public enum NotifyLevel { Always, ProblemsOnly, Never }

/// <summary>Program-wide preferences, stored as settings.json next to the jobs.</summary>
public sealed class AppSettings
{
    /// <summary>Closing the window keeps SyncSamurai in the tray. Off until the user chooses it.</summary>
    public bool CloseToTray { get; set; }
    /// <summary>The user has answered the "keep running in the tray?" question once.</summary>
    public bool CloseChoiceMade { get; set; }
    /// <summary>Don't warn on closing the window: just do what <see cref="CloseToTray"/> says.</summary>
    public bool SkipCloseWarning { get; set; }
    /// <summary>The installation (see <see cref="InstallStamp"/>) on which the close button has been asked about or set.
    /// After installing or reinstalling it no longer matches, so the next press of the X asks again.</summary>
    public string CloseAskedInstall { get; set; } = "";
    /// <summary>The installation on which Setup's guided taskbar pin has been shown.</summary>
    public string PinHelpInstall { get; set; } = "";
    /// <summary>What tells one installation from the next: Setup writes a new stamp beside the program each time.</summary>
    public static string InstallStamp()
    {
        try
        {
            string file = Path.Combine(AppContext.BaseDirectory, "install-stamp.txt");
            if (File.Exists(file)) return File.ReadAllText(file).Trim();
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        return SyncSamurai.Protocol.AppVersion.Text;
    }
    /// <summary>Earlier versions switched "keep in the tray" on by themselves; that is undone once.</summary>
    public bool CloseDefaultReset { get; set; }
    /// <summary>First start after a first-time install: offer the quick setup guide.</summary>
    public bool SetupGuidePending { get; set; }
    /// <summary>First start after a first-time install: once the taskbar-pin step is done or skipped, offer to create the first job (asked only once).</summary>
    public bool FirstJobOfferPending { get; set; }
    public bool StartWithWindows { get; set; }
    public int MaxParallelJobs { get; set; } = 1;
    public NotifyLevel Notify { get; set; } = NotifyLevel.ProblemsOnly;
    public bool AutomationPaused { get; set; }
    public int KeepLogsDays { get; set; } = 60;
    public bool TrayHintShown { get; set; }

    /// <summary>Appearance: follow Windows (default), or always light / always dark.</summary>
    public ThemeChoice Theme { get; set; } = ThemeChoice.System;
    /// <summary>A <see cref="Logos"/> id; "" is the standard logo.</summary>
    public string Logo { get; set; } = "";
    /// <summary>A BarColors id; "" draws progress bars in the look's own colour.</summary>
    public string ProgressColor { get; set; } = "";

    /// <summary>How many times the app window has been started (the "About the Developer" button shows every 3rd time).</summary>
    public int LaunchCount { get; set; }

    /// <summary>True once the donation screen has been opened; the button then stops glowing.</summary>
    public bool DonationVisited { get; set; }

    /// <summary>What was last looked at: "job:&lt;id&gt;", "all", "Backup Jobs" or "Sync Jobs". Shown again next time.</summary>
    public string LastView { get; set; } = "";

    /// <summary>Keyboard shortcuts the user changed: command id to two shortcuts ("" = none). Commands not listed keep their defaults.</summary>
    public Dictionary<string, string[]> Hotkeys { get; set; } = new();

    /// <summary>Show a job's files as a folder tree (off: a flat list).</summary>
    public bool ResultsTree { get; set; } = true;

    /// <summary>How the job list is ordered (NameAsc, NameDesc, UsedNew, UsedOld, AddedNew, AddedOld, Problems).</summary>
    public string JobSort { get; set; } = "NameAsc";

    /// <summary>How the Device Monitor orders a device's jobs (a <see cref="SyncSamurai.Receiver.MonitorSort"/> key).</summary>
    public string MonitorSort { get; set; } = "";

    /// <summary>When each job (by id) was last analyzed or synced, for "recently used".</summary>
    public Dictionary<string, DateTime> JobLastUsedUtc { get; set; } = new();

    /// <summary>Sound effects on or off (the speaker button on the main screen flips it).</summary>
    public bool SoundsEnabled { get; set; } = true;

    /// <summary>Played when a job finishes without problems (relative to the Sounds folder, or a full path; empty = none).</summary>
    public string SuccessSound { get; set; } = SoundFx.DefaultSuccess;

    /// <summary>Played when a job fails or finishes with errors.</summary>
    public string ErrorSound { get; set; } = SoundFx.DefaultError;

    /// <summary>Updates: look for a newer SyncSamurai by itself (at start-up and then about once a day).</summary>
    public bool AutoCheckUpdates { get; set; } = true;

    /// <summary>Updates: also download and install a newer version by itself, but only when no job is running.</summary>
    public bool AutoInstallUpdates { get; set; }

    /// <summary>Where updates come from: an https address or a folder / network share (empty = not set up yet).</summary>
    public string UpdateSource { get; set; } = "";

    public DateTime LastUpdateCheckUtc { get; set; }

    /// <summary>The template new jobs start from: file types and folders to include or leave out (Settings → Default filters).</summary>
    public SyncSamurai.Core.Models.FilterOptions DefaultFilters { get; set; } = new();

    /// <summary>A version the user chose to skip ("Skip this version").</summary>
    public string SkippedVersion { get; set; } = "";

    private static string FileFor(AppPaths p) => Path.Combine(p.DataDir, "settings.json");

    /// <summary>True before SyncSamurai has ever been started for this data folder.</summary>
    public static bool IsFirstRun(AppPaths paths) =>
        !File.Exists(FileFor(paths)) && new JobStore(paths).List().Count == 0;

    public static AppSettings Load(AppPaths paths)
    {
        var s = Read(paths);
        if (!s.CloseDefaultReset) { s.CloseToTray = false; s.CloseDefaultReset = true; }
        return s;
    }

    private static AppSettings Read(AppPaths paths)
    {
        try
        {
            string f = FileFor(paths);
            if (File.Exists(f)) return JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(f), JobStore.Json) ?? new();
        }
        catch { /* fall back to defaults */ }
        return new();
    }

    public void Save(AppPaths paths)
    {
        Directory.CreateDirectory(paths.DataDir);
        File.WriteAllText(FileFor(paths), JsonSerializer.Serialize(this, JobStore.Json));
    }
}

/// <summary>Per-user "start with Windows" entry (HKCU Run key). Only changed when the user flips the setting.</summary>
public static class StartupRegistration
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ValueName = "SyncSamurai";

    public static void Apply(bool enable, string? dataDirOverride)
    {
        using var key = Registry.CurrentUser.OpenSubKey(RunKey, writable: true) ?? Registry.CurrentUser.CreateSubKey(RunKey);
        if (!enable)
        {
            if (key.GetValue(ValueName) is not null) key.DeleteValue(ValueName, throwOnMissingValue: false);
            return;
        }
        string exe = Environment.ProcessPath ?? throw new InvalidOperationException("Can't find SyncSamurai.exe");
        string cmd = $"\"{exe}\" --minimized" + (dataDirOverride is null ? "" : $" --data-dir \"{dataDirOverride}\"");
        key.SetValue(ValueName, cmd);
    }

    public static bool IsEnabled()
    {
        using var key = Registry.CurrentUser.OpenSubKey(RunKey);
        return key?.GetValue(ValueName) is string s && s.Contains(Environment.ProcessPath ?? "\0", StringComparison.OrdinalIgnoreCase);
    }
}
