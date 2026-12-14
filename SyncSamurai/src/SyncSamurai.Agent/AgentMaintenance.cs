using System.Diagnostics;
using System.Text.Json;

namespace SyncSamurai.Agent;

/// <summary>Saving host information, stopping, uninstalling and the "agent is running" notice.</summary>
public static class AgentMaintenance
{
    public static string InstallDir => Path.GetDirectoryName(Environment.ProcessPath) ?? AppContext.BaseDirectory;

    /// <summary>
    /// Saves what the agent knows about its host and jobs (see <see cref="JobsBackup"/>) and returns the folder the copy
    /// is in. Fails if a copy was wanted and could not be written, so that an uninstall removes nothing.
    /// </summary>
    public static string SaveHostInfoCopy()
    {
        JobsBackup.Save();
        return JobsBackup.Folder;
    }

    /// <summary>Stops the running background agent of this account (it releases its lock when it ends).</summary>
    public static bool StopRunning()
    {
        if (!DaemonLock.IsHeld()) return false;   // nothing running (an old id file must never get another program stopped)
        try
        {
            string text = File.ReadAllText(DaemonLock.PidFile).Trim();
            if (int.TryParse(text, out int pid) && pid != Environment.ProcessId)
            {
                using var p = Process.GetProcessById(pid);
                p.Kill();
                p.WaitForExit(5000);
                return true;
            }
        }
        catch { /* not running */ }
        return false;
    }

    /// <summary>
    /// Starts the uninstall script that came with the agent, then the caller ends this process so its files can be removed.
    /// <paramref name="settings"/> is keep, copy (save a copy first, then remove) or remove. Returns true when the
    /// Windows tray program took the job over: it ends this agent itself, once the removal is really going ahead.
    /// </summary>
    public static bool StartUninstall(string settings, bool allAccounts)
    {
        if (settings is not ("keep" or "copy" or "remove")) throw new InvalidOperationException("choose what to do with the settings");
        string dir = InstallDir;
        ProcessStartInfo psi;
        if (OperatingSystem.IsWindows())
        {
            string script = Path.Combine(dir, "Uninstall-Agent.ps1");
            if (!File.Exists(script)) throw new InvalidOperationException("Uninstall-Agent.ps1 isn't next to ssagent.exe");
            using (var me = Process.GetCurrentProcess())
                if (me.SessionId == 0 || Environment.GetEnvironmentVariable("SSAGENT_UNINSTALL_VIA_TRAY") == "1")
                {
                    // Started with Windows: this agent has no desktop, so it can't show the administrator approval.
                    if (!HandToTray(settings, allAccounts, TimeSpan.FromSeconds(8)))
                        throw new InvalidOperationException("Start SyncSamurai Pro - Sync Backup Agent from the Start Menu (its icon appears near the clock), then press Uninstall now again.");
                    return true;
                }
            psi = new ProcessStartInfo("powershell.exe",
                $"-NoProfile -ExecutionPolicy Bypass -File \"{script}\" -Settings {settings} -Quiet" + (allAccounts ? " -AllAccounts" : ""))
            { UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = Path.GetTempPath() }; // not the folder being removed
        }
        else
        {
            string script = Path.Combine(dir, "uninstall.sh");
            if (!File.Exists(script)) throw new InvalidOperationException("uninstall.sh isn't next to ssagent");
            if (Autostart.BootEnabled)
                throw new InvalidOperationException("start at boot needs your administrator password to remove. In a terminal, run:  sh \"" + script + "\"");
            psi = new ProcessStartInfo("/bin/sh", $"\"{script}\" --{(settings == "keep" ? "keep-settings" : settings == "copy" ? "save-copy" : "remove-settings")}")
            { UseShellExecute = false, CreateNoWindow = true };
        }
        Process.Start(psi);
        return false;
    }

    /// <summary>The file the Windows tray program (Launcher.cs) watches for; it deletes it when it takes the request.</summary>
    public static string UninstallRequestFile => Path.Combine(AgentConfig.Folder, "uninstall-request");

    /// <summary>Asks the tray program to run the uninstaller on the desktop. False if no tray program took the request.</summary>
    public static bool HandToTray(string settings, bool allAccounts, TimeSpan wait)
    {
        string file = UninstallRequestFile;
        Directory.CreateDirectory(AgentConfig.Folder);
        File.WriteAllText(file, allAccounts ? settings + " all" : settings);
        var until = DateTime.UtcNow + wait;
        while (DateTime.UtcNow < until)
        {
            if (!File.Exists(file)) return true;
            Thread.Sleep(200);
        }
        File.Delete(file); // nothing must act on it later
        return false;
    }

    /// <summary>
    /// A short "the agent is running" notice when the agent is loaded (macOS and Linux; on Windows the tray icon in
    /// "SyncSamurai Pro - Sync Backup Agent.exe" shows it). The desktop closes it by itself: Linux after 10 seconds, macOS after its banner time.
    /// </summary>
    public static void ShowStartNotice()
    {
        if (OperatingSystem.IsWindows() || !AgentConfig.Load().ShowStartTip) return;
        const string title = "SyncSamurai Pro - Sync Backup Agent is running";
        string c = AgentConfig.Load().IsPaired ? $"Backing up to {AgentConfig.Load().ServerName}." : "Open the agent to pair it with your SyncSamurai Pro PC.";
        try
        {
            if (OperatingSystem.IsMacOS())
                Process.Start(new ProcessStartInfo("osascript", ["-e", $"display notification \"{c.Replace("\"", "")}\" with title \"{title}\""]) { UseShellExecute = false, CreateNoWindow = true });
            else
                Process.Start(new ProcessStartInfo("notify-send", ["-t", "10000", "-a", "SyncSamurai Pro - Sync Backup Agent", title, c]) { UseShellExecute = false, CreateNoWindow = true });
        }
        catch { /* no notification tool: the agent still runs */ }
    }
}
