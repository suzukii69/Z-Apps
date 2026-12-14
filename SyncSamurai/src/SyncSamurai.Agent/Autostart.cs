using System.Diagnostics;

namespace SyncSamurai.Agent;

/// <summary>
/// When the agent starts by itself: never, when this account signs in, (Windows) when any account signs in, or when the
/// computer starts, before anyone signs in ("boot", for unattended backups). Boot start always runs as this account, never
/// with more rights. Windows: a scheduled task, set up by Boot-Start.ps1, which has Windows ask for the account password;
/// macOS and Linux: boot-start.sh, run once with sudo.
/// Windows: the "Run" key (HKCU for this account, HKLM for every account); macOS: a LaunchAgent; Linux: a systemd user
/// service or an autostart entry. Only one agent ever runs per account (see <see cref="DaemonLock"/>), so more than one
/// way of starting it is harmless.
/// </summary>
public static class Autostart
{
    public const string Off = "off", SignIn = "signin", AllUsers = "allusers", Boot = "boot";

    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string RunName = "SyncSamurai Agent";
    private const string MacLabel = "com.syncsamurai.agent";

    private static string ExePath => Environment.ProcessPath ?? throw new InvalidOperationException("can't find ssagent");
    private static string Home => Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

    /// <summary>Written by the boot-start scripts while start at boot is set up for this account.</summary>
    private static string BootMarker => Path.Combine(AgentConfig.Folder, "boot-start");

    public static bool BootEnabled => File.Exists(BootMarker);

    /// <summary>What starts the agent now: off, signin, allusers or boot.</summary>
    public static string Current()
    {
        try
        {
            if (BootEnabled) return Boot;
            if (OperatingSystem.IsWindows()) return WindowsCurrent();
            if (OperatingSystem.IsMacOS()) return File.Exists(MacPlist) ? SignIn : Off;
            return LinuxUnit is { } u && File.Exists(u) || File.Exists(LinuxAutostart) ? SignIn : Off;
        }
        catch { return Off; }
    }

    public static bool SupportsAllUsers => OperatingSystem.IsWindows();

    public static void Set(string mode)
    {
        if (mode is not (Off or SignIn or AllUsers or Boot)) throw new InvalidOperationException("unknown start-up choice");
        if (mode == AllUsers && !SupportsAllUsers) throw new InvalidOperationException("starting for every account is only available on Windows");
        if (mode == Boot)
        {
            if (!BootEnabled) SetBoot(true);
            // Signing in still shows the tray icon (Windows) or notice; only one agent ever runs.
            if (OperatingSystem.IsWindows()) SetWindows(SignIn);
        }
        else
        {
            if (BootEnabled) SetBoot(false);
            if (OperatingSystem.IsWindows()) SetWindows(mode);
            else if (OperatingSystem.IsMacOS()) SetMac(mode);
            else SetLinux(mode);
            if (!OperatingSystem.IsWindows()) SetTray(mode != Off);
        }
        AgentLog.Write("Start automatically: " + mode switch
        {
            Off => "off", SignIn => "when this account signs in", Boot => "when the computer starts", _ => "when any account signs in",
        });
    }

    // ---------- start at boot ----------

    private static void SetBoot(bool enable)
    {
        string dir = Path.GetDirectoryName(ExePath)!;
        if (!OperatingSystem.IsWindows())
        {
            throw new InvalidOperationException("this needs your administrator password. In a terminal, run:  sudo sh \"" +
                                                Path.Combine(dir, "boot-start.sh") + "\" " + (enable ? "enable" : "disable"));
        }
        string script = Path.Combine(dir, "Boot-Start.ps1");
        if (!File.Exists(script)) throw new InvalidOperationException("Boot-Start.ps1 isn't next to ssagent.exe");
        // The agent started at boot has no desktop, so Windows can't show its approval or password windows from here.
        using (var me = Process.GetCurrentProcess())
            if (me.SessionId == 0)
                throw new InvalidOperationException("change this in the agent's window: Settings, then Start-up");
        Directory.CreateDirectory(AgentConfig.Folder);
        string user = $"{Environment.UserDomainName}\\{Environment.UserName}";
        var psi = new ProcessStartInfo("powershell.exe",
            $"-NoProfile -ExecutionPolicy Bypass -File \"{script}\" -Mode {(enable ? "enable" : "disable")} -User \"{user}\" -ConfigDir \"{AgentConfig.Folder.TrimEnd('\\')}\"")
        { Verb = "runas", UseShellExecute = true };
        try
        {
            using var p = Process.Start(psi)!;
            if (!p.WaitForExit(180000) || p.ExitCode != 0)
                throw new InvalidOperationException(enable ? "start at boot was not set up (see the window Windows opened)" : "start at boot could not be removed");
        }
        catch (System.ComponentModel.Win32Exception)
        {
            throw new InvalidOperationException("the administrator approval was cancelled, so nothing was changed");
        }
    }

    // ---------- Windows ----------

    private static string Launcher() => Path.Combine(Path.GetDirectoryName(ExePath)!, "SyncSamurai Pro Agent.exe");

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static string WindowsCurrent()
    {
        using (var k = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(RunKey))
            if (k?.GetValue(RunName) is string) return AllUsers;
        using (var k = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(RunKey))
            if (k?.GetValue(RunName) is string) return SignIn;
        return Off;
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static void SetWindows(string mode)
    {
        string cmd = $"\"{Launcher()}\" --background";
        // This account's entry.
        using (var k = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(RunKey))
        {
            if (mode == SignIn) k.SetValue(RunName, cmd);
            else k.DeleteValue(RunName, throwOnMissingValue: false);
        }
        // The all-accounts entry needs administrator approval (Windows asks).
        bool hasMachine;
        using (var k = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(RunKey)) hasMachine = k?.GetValue(RunName) is string;
        if (mode == AllUsers || hasMachine)
        {
            string ps = mode == AllUsers
                ? $"Set-ItemProperty -Path 'HKLM:\\{RunKey}' -Name '{RunName}' -Value '{cmd.Replace("'", "''")}'"
                : $"Remove-ItemProperty -Path 'HKLM:\\{RunKey}' -Name '{RunName}' -ErrorAction SilentlyContinue";
            RunElevatedPowerShell(ps);
        }
    }

    /// <summary>Runs a short PowerShell command as administrator (Windows shows its approval prompt).</summary>
    public static void RunElevatedPowerShell(string script)
    {
        string encoded = Convert.ToBase64String(System.Text.Encoding.Unicode.GetBytes(script));
        var psi = new ProcessStartInfo("powershell.exe", $"-NoProfile -ExecutionPolicy Bypass -EncodedCommand {encoded}")
        {
            Verb = "runas", UseShellExecute = true, WindowStyle = ProcessWindowStyle.Hidden,
        };
        try
        {
            using var p = Process.Start(psi);
            p?.WaitForExit(60000);
            if (p is { HasExited: true, ExitCode: not 0 }) throw new InvalidOperationException("Windows could not make that change for all accounts");
        }
        catch (System.ComponentModel.Win32Exception)
        {
            throw new InvalidOperationException("The administrator approval was cancelled, so nothing was changed for other accounts");
        }
    }

    // ---------- macOS ----------

    private static string MacPlist => Path.Combine(Home, "Library", "LaunchAgents", MacLabel + ".plist");

    private static void SetMac(string mode)
    {
        int uid = int.TryParse(Posix("id", "-u").Trim(), out int u) ? u : 501;
        Posix("launchctl", $"bootout gui/{uid}/{MacLabel}");
        if (mode == Off) { File.Delete(MacPlist); return; }
        Directory.CreateDirectory(Path.GetDirectoryName(MacPlist)!);
        File.WriteAllText(MacPlist, $"""
            <?xml version="1.0" encoding="UTF-8"?>
            <!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
            <plist version="1.0">
            <dict>
                <key>Label</key><string>{MacLabel}</string>
                <key>ProgramArguments</key><array><string>{ExePath}</string><string>run</string></array>
                <key>RunAtLoad</key><true/>
                <key>KeepAlive</key><dict><key>SuccessfulExit</key><false/></dict>
                <key>ProcessType</key><string>Background</string>
            </dict>
            </plist>
            """);
        // Not started here: this agent is already running (a second copy would just exit), and it starts at the next sign-in.
    }

    // ---------- Linux ----------

    private static string Config => Environment.GetEnvironmentVariable("XDG_CONFIG_HOME") is { Length: > 0 } x ? x : Path.Combine(Home, ".config");
    private static string? LinuxUnit => Path.Combine(Config, "systemd", "user", "syncsamurai-agent.service");
    private static string LinuxAutostart => Path.Combine(Config, "autostart", "syncsamurai-agent.desktop");

    private static void SetLinux(string mode)
    {
        bool systemd = File.Exists(LinuxUnit!);
        if (systemd)
        {
            Posix("systemctl", mode == Off ? "--user disable syncsamurai-agent.service" : "--user enable syncsamurai-agent.service");
            return;
        }
        if (mode == Off) { File.Delete(LinuxAutostart); return; }
        Directory.CreateDirectory(Path.GetDirectoryName(LinuxAutostart)!);
        File.WriteAllText(LinuxAutostart,
            $"[Desktop Entry]\nType=Application\nName=SyncSamurai Pro - Sync Backup Agent (background)\nExec=\"{ExePath}\" start\nTerminal=false\nNoDisplay=true\nX-GNOME-Autostart-enabled=true\n");
    }

    /// <summary>macOS and Linux: the tray icon starts at sign-in along with the agent (on Windows it is what starts it).</summary>
    private static void SetTray(bool on)
    {
        string app = Path.Combine(Path.GetDirectoryName(ExePath)!, "ssagent-app");
        bool mac = OperatingSystem.IsMacOS();
        string file = mac ? Path.Combine(Home, "Library", "LaunchAgents", MacLabel + ".tray.plist")
                          : Path.Combine(Config, "autostart", "syncsamurai-agent-tray.desktop");
        if (!on || !File.Exists(app)) { File.Delete(file); return; }
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, mac
            ? $"<?xml version=\"1.0\" encoding=\"UTF-8\"?>\n<plist version=\"1.0\"><dict><key>Label</key><string>{MacLabel}.tray</string>" +
              $"<key>ProgramArguments</key><array><string>{app}</string><string>--background</string></array><key>RunAtLoad</key><true/></dict></plist>\n"
            : $"[Desktop Entry]\nType=Application\nName=SyncSamurai Pro - Sync Backup Agent (tray icon)\nExec=\"{app}\" --background\nTerminal=false\nNoDisplay=true\nX-GNOME-Autostart-enabled=true\n");
    }

    private static string Posix(string file, string args)
    {
        try
        {
            var psi = new ProcessStartInfo(file, args) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true };
            using var p = Process.Start(psi)!;
            string o = p.StandardOutput.ReadToEnd();
            p.WaitForExit(15000);
            return o;
        }
        catch { return ""; }
    }
}
