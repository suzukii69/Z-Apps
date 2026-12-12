// "SyncSamurai Agent.exe" - the Windows agent's starter and system-tray icon. Window-less, so signing in to Windows or
// using the Start Menu shortcut never flashes a console window. Built with the .NET Framework compiler that ships with
// Windows (see tools\Build-Dist.ps1):
//   SyncSamurai Agent.exe                 start the agent if needed, open its settings page, keep the tray icon
//   SyncSamurai Agent.exe --background    what runs at sign-in: start the agent, show the tray icon and a tip bubble
// Only one tray icon (and one agent) runs per Windows account: a second start just opens the settings page.
using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Reflection;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows.Forms;

[assembly: AssemblyTitle("SyncSamurai Agent")]
[assembly: AssemblyProduct("SyncSamurai")]
[assembly: AssemblyVersion("1.0.0.0")]

static class Launcher
{
    static string dir, exe, self;
    static NotifyIcon tray;
    static System.Windows.Forms.Timer tipTimer, requestTimer;

    [STAThread]
    static int Main(string[] args)
    {
        self = Assembly.GetExecutingAssembly().Location;
        dir = Path.GetDirectoryName(self);
        exe = Path.Combine(dir, "ssagent.exe");
        if (!File.Exists(exe))
        {
            Problem("ssagent.exe is not next to this program." + Environment.NewLine + Environment.NewLine +
                "Extract the whole zip file first, then run Install.cmd from the extracted folder.");
            return 2;
        }
        bool background = args.Length > 0 && args[0] == "--background";

        bool first;
        Mutex mutex = new Mutex(true, @"Local\SyncSamuraiAgentTray", out first);
        if (!first)
        {
            // Already running in this account's tray: just open the settings page.
            if (!background) OpenSettings();
            return 0;
        }

        Application.EnableVisualStyles();
        Ssagent("start", true);                 // the background agent (it refuses to run twice)
        tray = new NotifyIcon();
        tray.Icon = Icon.ExtractAssociatedIcon(self);
        tray.Text = "SyncSamurai Agent";
        tray.ContextMenuStrip = BuildMenu();
        tray.MouseClick += delegate (object s, MouseEventArgs e) { if (e.Button == MouseButtons.Left) OpenSettings(); };
        tray.Visible = true;
        // The settings page of an agent started with Windows can't uninstall by itself: it leaves a request here.
        requestTimer = new System.Windows.Forms.Timer();
        requestTimer.Interval = 1000;
        requestTimer.Tick += delegate { TakeUninstallRequest(); };
        requestTimer.Start();
        if (!background) OpenSettings();        // after the icon, so there is something to see while the browser starts

        if (background && TipWanted())
        {
            tray.BalloonTipTitle = "SyncSamurai Agent is running";
            tray.BalloonTipText = "It backs up this computer to your SyncSamurai PC. Click here to open its settings.";
            tray.BalloonTipIcon = ToolTipIcon.Info;
            tray.BalloonTipClicked += delegate { OpenSettings(); };
            tray.ShowBalloonTip(10000);
            // Windows may keep a bubble longer than asked: after 10 seconds, take it down ourselves
            // (removing and re-adding the icon closes any bubble that is still showing).
            tipTimer = new System.Windows.Forms.Timer();
            tipTimer.Interval = 10000;
            tipTimer.Tick += delegate { tipTimer.Stop(); tray.Visible = false; tray.Visible = true; };
            tipTimer.Start();
        }

        Application.Run();
        GC.KeepAlive(mutex);
        return 0;
    }

    static void Problem(string text)
    {
        MessageBox.Show(text, "SyncSamurai Agent", MessageBoxButtons.OK, MessageBoxIcon.Warning);
    }

    // Opens the settings page in the browser, and says so when that fails instead of doing nothing.
    static void OpenSettings()
    {
        string why;
        try
        {
            var psi = new ProcessStartInfo(exe, "ui") { UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = dir };
            using (var p = Process.Start(psi))
            {
                if (!p.WaitForExit(30000) || p.ExitCode == 0) return;   // output is not read: "ui" may leave the agent running on it
                why = "The agent did not answer.";
            }
        }
        catch (Exception ex) { why = ex.Message; }
        Problem("The settings page could not be opened. " + why + Environment.NewLine + Environment.NewLine +
            "Check that your antivirus is not blocking ssagent.exe, and look in " +
            @"%LOCALAPPDATA%\SyncSamurai Agent\agent.log.");
    }

    static ContextMenuStrip BuildMenu()
    {
        var menu = new ContextMenuStrip();
        menu.Items.Add("Open settings page", null, delegate { OpenSettings(); });
        menu.Items.Add("Back up now", null, delegate { Ssagent("backup", false); });
        menu.Items.Add("Cancel a pending shutdown or restart", null, delegate { Ssagent("cancel-shutdown", false); });
        menu.Items.Add(new ToolStripSeparator());

        var settings = new ToolStripMenuItem("Settings");
        var never = new ToolStripMenuItem("Start automatically: never");
        var signin = new ToolStripMenuItem("Start automatically: when I sign in");
        var all = new ToolStripMenuItem("Start automatically: when anyone signs in (asks for approval)");
        var boot = new ToolStripMenuItem("Start automatically: when Windows starts, before sign-in (asks for approval)");
        var watch = new ToolStripMenuItem("Sync automatically when files change");
        var tip = new ToolStripMenuItem("Show a tip bubble when the agent starts");
        never.Click += delegate { Ssagent("autostart off", false); };
        signin.Click += delegate { Ssagent("autostart signin", false); };
        all.Click += delegate { Ssagent("autostart allusers", false); };
        boot.Click += delegate { Ssagent("autostart boot", false); };
        watch.Click += delegate { Ssagent(watch.Checked ? "watch off" : "watch on", false); };
        tip.Click += delegate { Ssagent("starttip " + (TipWanted() ? "off" : "on"), false); };
        var save = new ToolStripMenuItem("Save a copy of the host information…");
        save.Click += delegate
        {
            string o = Ssagent("save-settings", true);
            MessageBox.Show(o.Trim(), "SyncSamurai Agent", MessageBoxButtons.OK, MessageBoxIcon.Information);
        };
        var more = new ToolStripMenuItem("More settings and uninstall…");
        more.Click += delegate { OpenSettings(); };
        settings.DropDownItems.AddRange(new ToolStripItem[] { never, signin, all, boot, watch, tip, new ToolStripSeparator(), save, more });
        menu.Items.Add(settings);
        menu.Opening += delegate
        {
            string cur = Ssagent("autostart", true);
            never.Checked = cur.Contains("off");
            signin.Checked = cur.Contains("signin");
            all.Checked = cur.Contains("allusers");
            boot.Checked = cur.Contains("boot");
            tip.Checked = TipWanted();
            watch.Checked = Ssagent("watch", true).Contains(": on");
        };

        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Exit (stop the agent)", null, delegate
        {
            Ssagent("stop", true);
            tray.Visible = false;
            Application.Exit();
        });
        return menu;
    }

    static string ConfigDir()
    {
        string home = Environment.GetEnvironmentVariable("SSAGENT_HOME");
        if (string.IsNullOrEmpty(home)) home = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SyncSamurai Agent");
        return home;
    }

    // "keep", "copy" or "remove", optionally followed by " all" (every account). Runs the uninstaller here, on the desktop.
    static void TakeUninstallRequest()
    {
        string text;
        try
        {
            string f = Path.Combine(ConfigDir(), "uninstall-request");
            if (!File.Exists(f)) return;
            bool fresh = DateTime.UtcNow - File.GetLastWriteTimeUtc(f) < TimeSpan.FromMinutes(1);
            text = File.ReadAllText(f).Trim();
            File.Delete(f);                       // tells the agent the request was taken
            if (!fresh) return;
        }
        catch { return; }                         // still being written: next tick
        Match m = Regex.Match(text, "^(keep|copy|remove)( all)?$");
        if (!m.Success) return;
        string script = Path.Combine(dir, "Uninstall-Agent.ps1");
        var psi = new ProcessStartInfo("powershell.exe",
            "-NoProfile -ExecutionPolicy Bypass -File \"" + script + "\" -Settings " + m.Groups[1].Value + " -Quiet" + (m.Groups[2].Success ? " -AllAccounts" : ""))
        { UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = Path.GetTempPath() };
        ThreadPool.QueueUserWorkItem(delegate
        {
            // When it works, the uninstaller ends this tray program too; only a failure is left to report.
            try
            {
                using (var p = Process.Start(psi))
                {
                    p.WaitForExit();
                    if (p.ExitCode == 0) return;
                }
            }
            catch { }
            Problem("The agent was not removed. If Windows asked for approval, choose Yes and try again.");
        });
    }

    // Is the start-up tip wanted? (setting "ShowStartTip" in agent.json; on unless switched off)
    static bool TipWanted()
    {
        try
        {
            string f = Path.Combine(ConfigDir(), "agent.json");
            if (!File.Exists(f)) return true;
            return !Regex.IsMatch(File.ReadAllText(f), "\"ShowStartTip\"\\s*:\\s*false");
        }
        catch { return true; }
    }

    // Runs ssagent.exe hidden. When asked to wait it waits for it to finish; the text it printed is returned only for the
    // short commands (the "start" command leaves the agent running with the same output pipe, so it must not be read).
    static string Ssagent(string arguments, bool wait)
    {
        try
        {
            bool read = wait && (arguments.StartsWith("autostart") || arguments == "save-settings");
            var psi = new ProcessStartInfo(exe, arguments)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                WorkingDirectory = dir,
                RedirectStandardOutput = read,
            };
            using (var p = Process.Start(psi))
            {
                if (!wait) return "";
                string o = read ? p.StandardOutput.ReadToEnd() : "";
                p.WaitForExit(20000);
                return o;
            }
        }
        catch { return ""; }
    }
}
