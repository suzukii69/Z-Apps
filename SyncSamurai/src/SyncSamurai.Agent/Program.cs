using System.Diagnostics;
using Microsoft.AspNetCore.Builder;
using SyncSamurai.Agent;
using SyncSamurai.Protocol;

// ssagent - SyncSamurai Device Backup Agent (Windows, Linux, macOS)
//   ssagent run                       background mode: scheduled backups + the settings page (what the installer starts)
//   ssagent ui                        open the settings page in the browser
//   ssagent pair <pc[:port]> <code> [--name N] [--yes]
//   ssagent add <name> <folder> [--exclude "*.tmp,Cache/"] [--no-mirror-deletes]
//   ssagent remove <name> | list | suggest
//   ssagent backup [<name>]           back up now
//   ssagent restore <name> <to folder> [--overwrite]
//   ssagent status | unpair
//   ssagent autostart [off|signin|allusers|boot]   when the agent starts by itself
//   ssagent after-backup [none|shutdown|restart] [--even-if-signed-in]   what the computer does after a backup
//   ssagent cancel-shutdown                   stop a pending shutdown or restart
//   ssagent watch [on|off]                    sync as files change
//   ssagent jobs [save|list|import [file]|fresh|count]   save and bring back the folders and schedule
//   ssagent save-settings                     save a copy of the host information to Documents
//   ssagent stop                              stop the background agent
//   ssagent uninstall [--keep-settings|--save-copy|--remove-settings] [--all-accounts]

string cmd = args.Length > 0 ? args[0].ToLowerInvariant() : "help";
string? Opt(string name) { int i = Array.IndexOf(args, name); return i >= 0 && i + 1 < args.Length ? args[i + 1] : null; }
bool Flag(string name) => args.Contains(name);
var positional = new List<string>();
for (int i = 1; i < args.Length; i++)
{
    if (!args[i].StartsWith("--")) positional.Add(args[i]);
    else if (!IsFlag(args[i])) i++; // skip the option's value
}
static bool IsFlag(string a) => a is "--yes" or "--overwrite" or "--no-mirror-deletes" or "--keep-settings" or "--save-copy" or "--remove-settings" or "--all-accounts" or "--even-if-signed-in";
using var cts = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };

try
{
    switch (cmd)
    {
        case "run":
            return await RunDaemon(cts.Token);

        case "start":
            // Starts the background agent (no window) unless it is already running. Used by the installers.
            if (!DaemonLock.IsHeld()) StartInBackground();
            return 0;

        case "ui":
        {
            var c = AgentConfig.Load();
            if (!DaemonLock.IsHeld()) StartInBackground();
            // Also when it was already started: it may have taken its lock but not be answering yet.
            if (!await WaitForPort(c.UiPort, TimeSpan.FromSeconds(15), cts.Token))
            {
                Console.Error.WriteLine($"Error: the settings page isn't answering on port {c.UiPort}. See {AgentConfig.LogFile}");
                return 1;
            }
            string url = WebUi.Url(c.UiPort);
            Console.WriteLine("Settings page: " + url);
            OpenBrowser(url);
            return 0;
        }

        case "pair":
        {
            if (positional.Count < 2) return Usage();
            string server = ServerClient.NormalizeServer(positional[0]);
            using (var probe = new ServerClient(server, null))
            {
                var info = await probe.ProbeAsync(cts.Token);
                Console.WriteLine($"Found \"{info.ServerName}\" at {server}.");
                Console.WriteLine($"Its certificate: {Api.ShortFingerprint(info.Fingerprint)}");
                if (!Flag("--yes"))
                {
                    Console.Write("Does the PC show the same certificate? [y/N] ");
                    if (!(Console.ReadLine() ?? "").Trim().StartsWith("y", StringComparison.OrdinalIgnoreCase)) { Console.WriteLine("Not paired."); return 1; }
                }
                await Pairing.PairAsync(server, positional[1], Opt("--name") ?? Environment.MachineName, info.Fingerprint, cts.Token);
            }
            Console.WriteLine("Paired. Choose what to back up with 'ssagent ui' (or 'ssagent add').");
            return 0;
        }

        case "autostart":
            if (positional.Count == 0) Console.WriteLine("Start automatically: " + Autostart.Current());
            else { Autostart.Set(positional[0].ToLowerInvariant()); Console.WriteLine("Start automatically: " + Autostart.Current()); }
            return 0;

        case "after-backup":
        {
            if (positional.Count > 0)
            {
                string action = positional[0].ToLowerInvariant();
                if (action is not (PowerControl.None or PowerControl.Shutdown or PowerControl.Restart)) return Usage();
                AgentConfig.Update(c => { c.AfterBackup = action; c.SkipPowerIfSignedIn = !Flag("--even-if-signed-in"); });
            }
            var c = AgentConfig.Load();
            Console.WriteLine($"After a backup: {c.AfterBackup}" + (c.AfterBackup == PowerControl.None ? "" : c.SkipPowerIfSignedIn ? " (not while someone is signed in)" : " (even if someone is signed in)"));
            return 0;
        }

        case "watch":
            if (positional.Count > 0)
            {
                string on = positional[0].ToLowerInvariant();
                if (on is not ("on" or "off")) return Usage();
                AgentConfig.Update(c => c.WatchChanges = on == "on");
            }
            Console.WriteLine("Sync as files change: " + (AgentConfig.Load().WatchChanges ? "on" : "off"));
            return 0;

        case "cancel-shutdown":
            Console.WriteLine(PowerControl.Cancel() ? "Cancelled." : "There was no shutdown or restart to cancel.");
            return 0;

        case "jobs":
            switch (positional.FirstOrDefault()?.ToLowerInvariant() ?? "list")
            {
                case "count":
                    Console.WriteLine(AgentConfig.Load().Resources.Count);
                    return 0;
                case "save":
                    Console.WriteLine(JobsBackup.Save() is { } saved ? "Saved to " + saved : "There are no jobs to save.");
                    return 0;
                case "list":
                    var all = JobsBackup.List();
                    if (all.Count == 0) Console.WriteLine("No saved jobs found.");
                    foreach (var s in all) Console.WriteLine($"{s.SavedAt:g}  {s.File}\n      {string.Join(", ", s.Jobs)}");
                    return 0;
                case "import":
                    string file = positional.Count > 1 ? positional[1] : JobsBackup.List().FirstOrDefault()?.File ?? "";
                    if (file.Length == 0) { Console.Error.WriteLine("No saved jobs found."); return 1; }
                    var missing = JobsBackup.Import(file);
                    Console.WriteLine($"Imported {AgentConfig.Load().Resources.Count} job(s) from {file}");
                    foreach (var m in missing) Console.WriteLine("Not found on this computer: " + m);
                    return 0;
                case "fresh":
                    Console.WriteLine(JobsBackup.StartFresh() is { } kept ? "Started fresh. The old jobs are saved in " + kept : "There were no jobs.");
                    return 0;
                default:
                    return Usage();
            }

        case "starttip":
            if (positional.Count > 0) AgentConfig.Update(c => c.ShowStartTip = positional[0].Equals("on", StringComparison.OrdinalIgnoreCase));
            Console.WriteLine("Start-up notice: " + (AgentConfig.Load().ShowStartTip ? "on" : "off"));
            return 0;

        case "save-settings":
            string folder = AgentMaintenance.SaveHostInfoCopy();
            Console.WriteLine(AgentConfig.Load().Resources.Count > 0 ? "Saved to " + folder : "There are no jobs to save.");
            return 0;

        case "stop":
            Console.WriteLine(AgentMaintenance.StopRunning() ? "Stopped the background agent." : "The background agent wasn't running.");
            return 0;

        case "uninstall":
        {
            string how = Flag("--remove-settings") ? "remove" : Flag("--save-copy") ? "copy" : "keep";
            AgentMaintenance.StartUninstall(how, Flag("--all-accounts"));
            AgentMaintenance.StopRunning();
            return 0;
        }

        case "suggest":
            foreach (var s in ResourceDiscovery.Suggest()) Console.WriteLine($"{s.Name,-32} {s.Path}");
            return 0;

        case "add":
        {
            if (positional.Count < 2) return Usage();
            string name = positional[0], path = Path.GetFullPath(positional[1]);
            if (!ResourceDiscovery.Readable(path)) { Console.Error.WriteLine($"Can't read '{path}'."); return 1; }
            var excludes = (Opt("--exclude") ?? "*.tmp").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
            AgentConfig.Update(c =>
            {
                c.Resources.RemoveAll(r => r.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
                c.Resources.Add(new ResourceConfig { Name = name, Path = path, Exclude = excludes, MirrorDeletes = !Flag("--no-mirror-deletes") });
            });
            Console.WriteLine($"Will back up '{path}' as '{name}'.");
            return 0;
        }

        case "remove":
        {
            if (positional.Count < 1) return Usage();
            int n = 0;
            AgentConfig.Update(c => n = c.Resources.RemoveAll(r => r.Name.Equals(positional[0], StringComparison.OrdinalIgnoreCase)));
            Console.WriteLine(n > 0 ? "Removed (the copy on the PC is kept)." : "No such item.");
            return n > 0 ? 0 : 1;
        }

        case "list":
        {
            var c = AgentConfig.Load();
            if (c.Resources.Count == 0) Console.WriteLine("Nothing chosen yet. See 'ssagent suggest', then 'ssagent add'.");
            foreach (var r in c.Resources)
                Console.WriteLine($"{(r.Enabled ? "[x]" : "[ ]")} {r.Name,-24} {r.Path}  (leave out: {string.Join(", ", r.Exclude)}; mirror deletes {(r.MirrorDeletes ? "on" : "off")})");
            return 0;
        }

        case "backup":
        {
            var report = await BackupRunner.RunAsync(AgentConfig.Load(), positional.FirstOrDefault(), cts.Token);
            Console.WriteLine(report.Summary);
            await PowerControl.AfterBackupAsync(report);
            if (PowerControl.Pending.Length > 0) Console.WriteLine($"The computer will {PowerControl.Pending} in two minutes ('ssagent cancel-shutdown' stops it on Windows).");
            return report.Errors > 0 || report.Warnings.Count > 0 ? 2 : 0;
        }

        case "restore":
        {
            if (positional.Count < 2) return Usage();
            var (restored, skipped) = await BackupRunner.RestoreAsync(AgentConfig.Load(), positional[0], positional[1], Flag("--overwrite"), cts.Token);
            Console.WriteLine($"Restored {restored} file(s)" + (skipped > 0 ? $"; {skipped} already there were left alone (use --overwrite to replace them)." : "."));
            return 0;
        }

        case "status":
        {
            var c = AgentConfig.Load();
            Console.WriteLine(c.IsPaired ? $"Paired with {c.ServerName} ({c.Server}), certificate {Api.ShortFingerprint(c.Fingerprint)}" : "Not paired.");
            Console.WriteLine($"Device name: {c.DeviceName}; backs up {Schedule.Describe(c)}; {c.Resources.Count(r => r.Enabled)} item(s) to back up");
            Console.WriteLine($"Last backup: {(c.LastRunUtc is { } t ? t.ToLocalTime().ToString("g") + " - " + c.LastResult : "never")}");
            Console.WriteLine($"Settings and log: {AgentConfig.Folder}");
            return 0;
        }

        case "unpair":
            AgentConfig.Update(c => { c.Server = ""; c.ProtectedToken = ""; c.Fingerprint = ""; c.DeviceId = ""; });
            Console.WriteLine("Unpaired. The backup on the PC is kept.");
            return 0;

        default:
            return Usage();
    }
}
catch (ServerException ex) { Console.Error.WriteLine("Error: " + ex.Message); return 1; }
catch (OperationCanceledException) { Console.Error.WriteLine("Stopped."); return 1; }
catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
{
    Console.Error.WriteLine("Error: " + ex.Message);
    return 1;
}

static int Usage()
{
    Console.WriteLine("""
        SyncSamurai Device Backup Agent

          ssagent ui                               open the settings page (pair, choose folders, restore)
          ssagent pair <pc[:port]> <code> [--name N] [--yes]
          ssagent suggest                          folders on this machine that can be backed up
          ssagent add <name> <folder> [--exclude "*.tmp,Cache/"] [--no-mirror-deletes]
          ssagent remove <name>  |  ssagent list
          ssagent backup [<name>]                  back up now
          ssagent restore <name> <to folder> [--overwrite]
          ssagent status  |  ssagent unpair
          ssagent run                              background mode (scheduled backups + settings page)
          ssagent start                            start background mode without a window, if not running
          ssagent autostart [off|signin|allusers|boot]  start automatically: never / when you sign in / (Windows) when
                                                   anyone signs in / when the computer starts, before anyone signs in
          ssagent after-backup [none|shutdown|restart] [--even-if-signed-in]
          ssagent cancel-shutdown                  stop a pending shutdown or restart
          ssagent watch [on|off]                   sync a folder shortly after its files change
          ssagent jobs [save|list|import [file]|fresh]   save the folders and schedule, and bring them back
          ssagent save-settings                    save a copy of the host information to Documents
          ssagent stop                             stop the background agent
          ssagent uninstall [--keep-settings|--save-copy|--remove-settings] [--all-accounts]
        """);
    return 64;
}

static async Task<int> RunDaemon(CancellationToken ct)
{
    using var instance = DaemonLock.TryTake();
    if (instance is null)
    {
        Console.WriteLine("The SyncSamurai agent is already running.");
        return 0;
    }
    File.WriteAllText(DaemonLock.PidFile, Environment.ProcessId.ToString());
    var cfg = AgentConfig.Load();
    AgentLog.Line += Console.WriteLine;
    WebApplication? ui = null;
    try { ui = await WebUi.StartAsync(cfg.UiPort, ct); }
    catch (Exception ex) { AgentLog.Write($"Settings page not available (port {cfg.UiPort}): {ex.Message}"); }
    AgentLog.Write($"Agent running ({BackupRunner.Platform}). Settings page: http://127.0.0.1:{cfg.UiPort}/ (open with 'ssagent ui').");
    AgentMaintenance.ShowStartNotice();

    await Daemon.RunAsync(ct);
    if (ui is not null) await ui.StopAsync();
    return 0;
}

static void StartInBackground()
{
    string exe = Environment.ProcessPath ?? throw new InvalidOperationException("can't find ssagent");
    var psi = new ProcessStartInfo(exe, "run")
    {
        UseShellExecute = false,
        CreateNoWindow = true,
        RedirectStandardInput = false,
        RedirectStandardOutput = false,
        WorkingDirectory = AppContext.BaseDirectory,
    };
    Process.Start(psi);
    Console.WriteLine("Started the background agent.");
}

static async Task<bool> WaitForPort(int port, TimeSpan max, CancellationToken ct)
{
    var until = DateTime.UtcNow + max;
    while (DateTime.UtcNow < until && !ct.IsCancellationRequested)
    {
        try
        {
            using var tcp = new System.Net.Sockets.TcpClient();
            await tcp.ConnectAsync(System.Net.IPAddress.Loopback, port, ct);
            return true;
        }
        catch (System.Net.Sockets.SocketException) { await Task.Delay(250, ct); }
    }
    return false;
}

static void OpenBrowser(string url)
{
    try
    {
        if (OperatingSystem.IsWindows()) Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
        else if (OperatingSystem.IsMacOS()) Process.Start("open", url);
        else Process.Start("xdg-open", url);
    }
    catch { /* the URL is printed anyway */ }
}
