using System.Diagnostics;

namespace SyncSamurai.Agent;

/// <summary>
/// "When a backup finishes": leave the computer on, shut it down or restart it. Only after a backup that completed with
/// nothing left behind, always with a two-minute warning that can be cancelled, and (unless switched off) never while
/// somebody is signed in.
/// SSAGENT_POWER_DRYRUN=1 writes what would be done to the log instead of doing it (for testing).
/// </summary>
public static class PowerControl
{
    public const string None = "none", Shutdown = "shutdown", Restart = "restart";
    public const int WarnSeconds = 120;

    private static readonly object Gate = new();
    private static CancellationTokenSource? _waiting;

    /// <summary>"shutdown" or "restart" while the warning is running, otherwise "".</summary>
    public static string Pending { get; private set; } = "";
    public static DateTime PendingAtUtc { get; private set; }

    private static bool DryRun => Environment.GetEnvironmentVariable("SSAGENT_POWER_DRYRUN") == "1";

    /// <summary>Why nothing should happen after this backup, or null when the chosen action should be taken.</summary>
    public static string? WhyNot(string action, bool skipIfSignedIn, BackupReport report, Func<bool> someoneSignedIn)
    {
        if (action is not (Shutdown or Restart)) return "";
        if (report.Resources == 0) return "nothing was chosen to back up";
        if (report.Errors > 0 || report.Warnings.Count > 0) return "the backup did not complete cleanly";
        if (skipIfSignedIn && someoneSignedIn()) return "someone is signed in";
        return null;
    }

    /// <summary>What a run of these jobs asks for: shutting down if any of them wants it, else restarting if any does.</summary>
    public static string Wanted(AgentConfig cfg, IReadOnlyCollection<ResourceConfig> jobs)
    {
        if (jobs.Count == 0) return cfg.AfterBackup;
        var asked = jobs.Select(r => r.AfterBackup is None or Shutdown or Restart ? r.AfterBackup : cfg.AfterBackup).ToList();
        return asked.Contains(Shutdown) ? Shutdown : asked.Contains(Restart) ? Restart : None;
    }

    /// <summary>
    /// Takes the action chosen in the settings, if it applies. The returned task ends when the action has been handed to
    /// the system (or was cancelled); on Windows that is at once, because Windows runs the countdown itself.
    /// </summary>
    public static Task AfterBackupAsync(BackupReport report)
    {
        var cfg = AgentConfig.Load();
        string action = report.AfterBackup ?? cfg.AfterBackup;
        string? why = WhyNot(action, cfg.SkipPowerIfSignedIn, report, SomeoneSignedIn);
        if (why is not null)
        {
            if (why.Length > 0) AgentLog.Write($"Not going to {Verb(action)}: {why}.");
            return Task.CompletedTask;
        }

        var cts = new CancellationTokenSource();
        lock (Gate)
        {
            _waiting?.Cancel();
            _waiting = cts;
            Pending = action;
            PendingAtUtc = DateTime.UtcNow.AddSeconds(WarnSeconds);
        }
        AgentLog.Write($"Backup complete: the computer will {Verb(action)} in {WarnSeconds / 60} minutes. Cancel it in the agent's window, or with 'ssagent cancel-shutdown'.");

        RunMonitor.Notify(Notice.Important, "Backup complete", $"This computer will {Verb(action)} in {WarnSeconds / 60} minutes. Open the agent to cancel.");

        // Windows shows its own warning and keeps the countdown even if this program ends.
        if (OperatingSystem.IsWindows())
        {
            if (!DryRun && !Run("shutdown.exe", [action == Restart ? "/r" : "/s", "/t", WarnSeconds.ToString(), "/c",
                    $"SyncSamurai: the backup is complete. This PC will {Verb(action)} in {WarnSeconds / 60} minutes."]))
            {
                AgentLog.Write($"Windows would not {Verb(action)} the PC.");
                Clear(cts);
                return Task.CompletedTask;
            }
            _ = ExpireAsync(cts);
            return Task.CompletedTask;
        }
        return WaitThenActAsync(action, cts);
    }

    /// <summary>Stops a pending shutdown or restart. False if there was none.</summary>
    public static bool Cancel()
    {
        bool had;
        lock (Gate)
        {
            had = Pending.Length > 0;
            _waiting?.Cancel();
            _waiting = null;
            Pending = "";
        }
        // On Windows the countdown belongs to Windows, so it can be stopped from another process too.
        if (OperatingSystem.IsWindows() && !DryRun) had = Run("shutdown.exe", ["/a"]) || had;
        if (had) AgentLog.Write("The shutdown or restart was cancelled.");
        return had;
    }

    private static void Clear(CancellationTokenSource mine)
    {
        lock (Gate) if (_waiting == mine) { _waiting = null; Pending = ""; }
    }

    private static async Task ExpireAsync(CancellationTokenSource cts)
    {
        try { await Task.Delay(TimeSpan.FromSeconds(WarnSeconds), cts.Token); Clear(cts); }
        catch (OperationCanceledException) { }
    }

    private static async Task WaitThenActAsync(string action, CancellationTokenSource cts)
    {
        try { await Task.Delay(TimeSpan.FromSeconds(DryRun ? 3 : WarnSeconds), cts.Token); }
        catch (OperationCanceledException) { return; }
        Clear(cts);
        if (DryRun) { AgentLog.Write($"(test) would {Verb(action)} now."); return; }
        string flag = action == Restart ? "-r" : "-h";
        bool done = OperatingSystem.IsMacOS()
            ? Run("sudo", ["-n", "/sbin/shutdown", flag, "now"]) ||
              Run("osascript", ["-e", $"tell application \"System Events\" to {(action == Restart ? "restart" : "shut down")}"])
            : Run("systemctl", ["--no-ask-password", action == Restart ? "reboot" : "poweroff"]) ||
              Run("sudo", ["-n", "shutdown", flag, "now"]);
        if (!done)
            AgentLog.Write($"The system would not let the agent {Verb(action)} the computer. Run once:  sudo sh \"{Path.Combine(AgentMaintenance.InstallDir, "boot-start.sh")}\" enable");
    }

    private static string Verb(string action) => action == Restart ? "restart" : "shut down";

    /// <summary>Is a person signed in to this computer right now?</summary>
    public static bool SomeoneSignedIn()
    {
        try
        {
            if (OperatingSystem.IsWindows())
            {
                // Every signed-in desktop has its own Explorer; the start-up session (0) has none.
                var shells = Process.GetProcessesByName("explorer");
                try { return shells.Any(p => p.SessionId != 0); }
                finally { foreach (var p in shells) p.Dispose(); }
            }
            return Output("who", []).Trim().Length > 0 ||
                   (!OperatingSystem.IsMacOS() && Output("loginctl", ["list-sessions", "--no-legend"]).Contains("seat"));
        }
        catch { return true; } // when in doubt, leave the computer on
    }

    private static bool Run(string file, string[] args)
    {
        try
        {
            using var p = Process.Start(new ProcessStartInfo(file, args) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true, RedirectStandardOutput = true })!;
            p.StandardOutput.ReadToEnd();
            return p.WaitForExit(30000) && p.ExitCode == 0;
        }
        catch { return false; }
    }

    private static string Output(string file, string[] args)
    {
        using var p = Process.Start(new ProcessStartInfo(file, args) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true })!;
        string o = p.StandardOutput.ReadToEnd();
        p.WaitForExit(15000);
        return o;
    }
}
