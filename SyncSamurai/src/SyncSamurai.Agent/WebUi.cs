using System.Security.Cryptography;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using SyncSamurai.Protocol;

namespace SyncSamurai.Agent;

/// <summary>
/// The agent's settings page, at http://127.0.0.1:47322 on this machine only. Every request needs the secret in
/// ui-token (the "ssagent ui" command opens the page with it), and the Host header must be the loopback address,
/// so other web pages and other machines can't drive it.
/// </summary>
public static class WebUi
{
    private static string TokenFile => Path.Combine(AgentConfig.Folder, "ui-token");

    public static string Token()
    {
        Directory.CreateDirectory(AgentConfig.Folder);
        if (File.Exists(TokenFile)) return File.ReadAllText(TokenFile).Trim();
        string t = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
        File.WriteAllText(TokenFile, t);
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(TokenFile, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        return t;
    }

    public static string Url(int port) => $"http://127.0.0.1:{port}/?t={Token()}";

    public sealed record ProbeRequest(string Server);
    public sealed record PairUiRequest(string Server, string Code, string DeviceName, string Fingerprint);
    public sealed record SettingsRequest(string DeviceName, string ScheduleUnit, int ScheduleEvery, int SpeedLimitKBps, string? AfterBackup,
        bool? SkipPowerIfSignedIn, bool? WatchChanges, bool? AllowPcRequests, bool? AllowPcJobs = null);
    public sealed record ImportRequest(string File);
    public sealed record RestoreBrowseRequest(string Resource, string? Folder);
    public sealed record OpenFolderRequest(string Path);
    public sealed record BrowseRequest(string? Path);
    public sealed record AutostartRequest(string Mode, bool? ShowStartTip);
    public sealed record UninstallRequest(string Settings, bool AllAccounts);

    public static async Task<WebApplication> StartAsync(int port, CancellationToken stopping)
    {
        string token = Token();
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(k => k.ListenLocalhost(port));
        var app = builder.Build();

        app.Use(async (ctx, next) =>
        {
            string host = ctx.Request.Host.Host;
            if (host is not ("127.0.0.1" or "localhost" or "[::1]" or "::1")) { ctx.Response.StatusCode = 403; return; }
            bool page = ctx.Request.Path == "/";
            string given = page ? ctx.Request.Query["t"].ToString() : ctx.Request.Headers["X-SS-Token"].ToString();
            if (!CryptographicOperations.FixedTimeEquals(System.Text.Encoding.UTF8.GetBytes(given), System.Text.Encoding.UTF8.GetBytes(token)))
            {
                ctx.Response.StatusCode = 403;
                ctx.Response.ContentType = "text/plain";
                await ctx.Response.WriteAsync("Open this page with the command:  ssagent ui");
                return;
            }
            ctx.Response.Headers["X-Frame-Options"] = "DENY";
            ctx.Response.Headers["Cache-Control"] = "no-store";
            try { await next(ctx); }
            catch (Exception ex) when (ex is ServerException or IOException or UnauthorizedAccessException or InvalidOperationException)
            {
                ctx.Response.StatusCode = 400;
                await ctx.Response.WriteAsJsonAsync(new ErrorBody(ex.Message));
            }
        });

        app.MapGet("/", () =>
        {
            using var s = typeof(WebUi).Assembly.GetManifestResourceStream("SyncSamurai.Agent.WebUi.html")!;
            string html = new StreamReader(s).ReadToEnd().Replace("{{TOKEN}}", token);
            return Results.Content(html, "text/html; charset=utf-8");
        });

        app.MapGet("/api/state", () =>
        {
            var c = AgentConfig.Load();
            return Results.Json(new
            {
                paired = c.IsPaired, c.Server, c.ServerName, fingerprint = c.Fingerprint.Length > 0 ? Api.ShortFingerprint(c.Fingerprint) : "",
                c.DeviceName, c.Resources, scheduleUnit = Schedule.Of(c).Unit, scheduleEvery = Schedule.Of(c).Every, c.SpeedLimitKBps,
                nextRun = Schedule.Next(c) is { } next ? next <= DateTime.UtcNow ? "now" : next.ToLocalTime().ToString("G") : "",
                lastRun = c.LastRunUtc?.ToLocalTime().ToString("g"), c.LastResult,
                running = BackupRunner.IsRunning, progress = BackupRunner.Progress,
                suggestions = ResourceDiscovery.Suggest(), log = AgentLog.Tail(40), platform = BackupRunner.Platform, version = BackupRunner.Version,
                autostart = Autostart.Current(), allUsersStart = Autostart.SupportsAllUsers, c.ShowStartTip, installDir = AgentMaintenance.InstallDir,
                c.AfterBackup, c.SkipPowerIfSignedIn, powerPending = PowerControl.Pending,
                c.WatchChanges, c.AllowPcRequests, c.AllowPcJobs, changed = ChangeWatcher.Changed, restoreStatus = RestoreEngine.Status,
                documents = RestoreEngine.DocumentsFolder,
                powerSeconds = Math.Max(0, (int)(PowerControl.PendingAtUtc - DateTime.UtcNow).TotalSeconds),
            });
        });

        app.MapPost("/api/probe", async (ProbeRequest r) =>
        {
            using var client = new ServerClient(r.Server, null);
            var info = await client.ProbeAsync();
            return Results.Json(new { info.ServerName, fingerprint = info.Fingerprint, shortFingerprint = Api.ShortFingerprint(info.Fingerprint), info.PairingOpen });
        });

        app.MapPost("/api/pair", async (PairUiRequest r) =>
        {
            await Pairing.PairAsync(r.Server, r.Code, r.DeviceName, r.Fingerprint, CancellationToken.None);
            return Results.Json(new { ok = true });
        });

        app.MapPost("/api/unpair", () =>
        {
            AgentConfig.Update(c => { c.Server = ""; c.ProtectedToken = ""; c.Fingerprint = ""; c.DeviceId = ""; c.ServerName = ""; });
            AgentLog.Write("Unpaired from the PC.");
            return Results.Json(new { ok = true });
        });

        app.MapPost("/api/resources", (List<ResourceConfig> resources) =>
        {
            foreach (var r in resources)
            {
                r.Name = r.Name.Trim();
                r.Path = r.Path.Trim();
                if (!JobsBackup.ValidName(r.Name))
                    throw new InvalidOperationException($"'{r.Name}' can't be used as a name");
                if (!Path.IsPathFullyQualified(r.Path)) throw new InvalidOperationException($"'{r.Path}' needs to be a full path");
            }
            if (resources.GroupBy(r => r.Name, StringComparer.OrdinalIgnoreCase).Any(g => g.Count() > 1))
                throw new InvalidOperationException("each item needs its own name");
            AgentConfig.Update(c =>
            {
                // A job from the PC that is deleted here stays deleted.
                foreach (var gone in c.Resources.Where(o => o.PcJobId.Length > 0 && resources.All(n => n.PcJobId != o.PcJobId)))
                    if (!c.DeclinedPcJobs.Contains(gone.PcJobId)) c.DeclinedPcJobs.Add(gone.PcJobId);
                c.Resources = resources;
            });
            return Results.Json(new { ok = true });
        });

        // The folder chooser in "What to back up": lists the folders of a place on THIS machine (the page is local-only).
        app.MapPost("/api/browse", (BrowseRequest r) =>
        {
            var places = new List<object>();
            foreach (var sug in ResourceDiscovery.Suggest()) places.Add(new { name = sug.Name, path = sug.Path });
            string path = (r.Path ?? "").Trim();
            if (path.Length == 0) return Results.Json(new { path = "", parent = (string?)null, folders = new List<object>(), places });
            if (!Path.IsPathFullyQualified(path) || !Directory.Exists(path)) throw new InvalidOperationException($"'{path}' isn't a folder on this machine");
            path = Path.GetFullPath(path);
            var folders = new List<object>();
            try
            {
                foreach (var d in new DirectoryInfo(path).EnumerateDirectories().OrderBy(d => d.Name, StringComparer.OrdinalIgnoreCase))
                {
                    if ((d.Attributes & FileAttributes.Hidden) != 0 || (d.Attributes & FileAttributes.System) != 0 || d.Name.StartsWith('.')) continue;
                    folders.Add(new { name = d.Name, path = d.FullName });
                }
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException) { throw new InvalidOperationException("this folder can't be opened"); }
            string? parent = Path.GetDirectoryName(path.TrimEnd(Path.DirectorySeparatorChar));
            return Results.Json(new { path, parent, folders, places });
        });

        app.MapPost("/api/autostart", (AutostartRequest r) =>
        {
            if (r.Mode.Length > 0) Autostart.Set(r.Mode);
            if (r.ShowStartTip is { } tip) AgentConfig.Update(c => c.ShowStartTip = tip);
            return Results.Json(new { ok = true, autostart = Autostart.Current() });
        });

        app.MapPost("/api/save-settings", () => Results.Json(new { folder = AgentMaintenance.SaveHostInfoCopy() }));

        app.MapPost("/api/uninstall", (UninstallRequest r) =>
        {
            if (r.Settings == "copy") AgentMaintenance.SaveHostInfoCopy(); // if this fails, nothing is uninstalled
            bool tray = AgentMaintenance.StartUninstall(r.Settings, r.AllAccounts);
            if (!tray) _ = Task.Run(async () => { await Task.Delay(800); Environment.Exit(0); }); // let the answer go out, then end so the files can be removed
            return Results.Json(new { ok = true, tray });
        });

        app.MapPost("/api/settings", (SettingsRequest r) =>
        {
            AgentConfig.Update(c =>
            {
                if (r.DeviceName.Trim().Length > 0) c.DeviceName = r.DeviceName.Trim();
                Schedule.Set(c, r.ScheduleUnit, r.ScheduleEvery);
                c.SpeedLimitKBps = Math.Max(0, r.SpeedLimitKBps);
                if (r.AfterBackup is PowerControl.None or PowerControl.Shutdown or PowerControl.Restart) c.AfterBackup = r.AfterBackup;
                if (r.SkipPowerIfSignedIn is { } skip) c.SkipPowerIfSignedIn = skip;
                if (r.WatchChanges is { } watch) c.WatchChanges = watch;
                if (r.AllowPcRequests is { } allow) c.AllowPcRequests = allow;
                if (r.AllowPcJobs is { } pcJobs) c.AllowPcJobs = pcJobs;
            });
            return Results.Json(new { ok = true });
        });

        app.MapPost("/api/backup", () =>
        {
            if (BackupRunner.IsRunning) throw new InvalidOperationException("a backup is already running");
            _ = Task.Run(async () =>
            {
                try { await PowerControl.AfterBackupAsync(await BackupRunner.RunAsync(AgentConfig.Load(), null, stopping)); } catch { /* logged */ }
            });
            return Results.Json(new { ok = true });
        });

        app.MapPost("/api/cancel-power", () => Results.Json(new { cancelled = PowerControl.Cancel() }));

        app.MapGet("/api/jobs", () => Results.Json(new
        {
            folder = JobsBackup.Folder,
            saved = JobsBackup.List().Select(s => new { file = s.File, savedAt = s.SavedAt.ToString("g"), s.DeviceName, s.PcName, s.Jobs }),
        }));

        app.MapPost("/api/jobs/save", () => Results.Json(new
        {
            file = JobsBackup.Save() ?? throw new InvalidOperationException("there are no jobs to save yet"),
        }));

        app.MapPost("/api/jobs/import", (ImportRequest r) => Results.Json(new { missing = JobsBackup.Import(r.File) }));

        app.MapPost("/api/jobs/delete-copy", (ImportRequest r) => { JobsBackup.Delete(r.File); return Results.Json(new { ok = true }); });

        // Restore: what is on the PC, what a choice would do, doing it, and opening the folder it went to.
        app.MapPost("/api/restore/items", async () => Results.Json(await RestoreEngine.ItemsAsync(AgentConfig.Load(), stopping)));
        app.MapPost("/api/restore/browse", async (RestoreBrowseRequest r) =>
            Results.Json(await RestoreEngine.BrowseAsync(AgentConfig.Load(), r.Resource, r.Folder ?? "", stopping)));
        app.MapPost("/api/restore/plan", async (RestoreOptions o) => Results.Json(await RestoreEngine.PlanAsync(AgentConfig.Load(), o, stopping)));
        app.MapPost("/api/restore", async (RestoreOptions o) =>
        {
            var r = await RestoreEngine.RunAsync(AgentConfig.Load(), o, stopping);
            AgentLog.Write($"Restored {r.Restored} file(s) of '{o.Resource}' to {r.Destination}"
                + (r.Identical > 0 ? $"; {r.Identical} already there and the same" : "") + (r.Skipped > 0 ? $"; {r.Skipped} different ones left alone" : "")
                + (r.Renamed > 0 ? $"; {r.Renamed} kept next to the existing file" : "") + (r.Failed.Count > 0 ? $"; {r.Failed.Count} could not be restored" : ""));
            return Results.Json(r);
        });
        app.MapPost("/api/restore/open", (OpenFolderRequest r) =>
        {
            // Only the folder the last restore went to.
            if (RestoreEngine.LastDestination.Length == 0 || !string.Equals(Path.GetFullPath(r.Path), RestoreEngine.LastDestination, StringComparison.OrdinalIgnoreCase)
                || !Directory.Exists(RestoreEngine.LastDestination)) throw new InvalidOperationException("that folder can't be opened");
            string exe = OperatingSystem.IsWindows() ? "explorer.exe" : OperatingSystem.IsMacOS() ? "open" : "xdg-open";
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(exe) { ArgumentList = { RestoreEngine.LastDestination }, UseShellExecute = false });
            return Results.Json(new { ok = true });
        });

        await app.StartAsync(stopping);
        return app;
    }
}

public static class Pairing
{
    /// <summary>Pairs with the PC. <paramref name="expectedFingerprint"/> is what the user confirmed on screen.</summary>
    public static async Task PairAsync(string server, string code, string deviceName, string expectedFingerprint, CancellationToken ct)
    {
        server = ServerClient.NormalizeServer(server);
        using var client = new ServerClient(server, expectedFingerprint);
        var info = await client.ProbeAsync(ct);
        if (!string.Equals(info.Fingerprint, expectedFingerprint, StringComparison.OrdinalIgnoreCase))
            throw new ServerException("the PC's certificate changed during pairing; try again");
        string name = deviceName.Trim().Length > 0 ? deviceName.Trim() : Environment.MachineName;
        var resp = await client.PairAsync(new PairRequest(code.Replace(" ", "").Trim(), name, BackupRunner.Platform, BackupRunner.Version), ct);
        AgentConfig.Update(c =>
        {
            c.Server = server;
            c.ServerName = resp.ServerName;
            c.Fingerprint = info.Fingerprint;
            c.DeviceId = resp.DeviceId;
            c.DeviceName = name;
            c.SetToken(resp.Token);
        });
        AgentLog.Write($"Paired with {resp.ServerName} ({server}).");
    }
}
