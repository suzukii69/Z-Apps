using System.Security.Cryptography;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using SyncSamurai.Protocol;

namespace SyncSamurai.Agent;

/// <summary>
/// What the agent's window talks to, at http://127.0.0.1:47322 on this machine only (there is no web page). Every
/// request needs the secret in ui-token, which only this account can read, and the Host header must be the loopback
/// address, so web pages and other machines can't drive the agent.
/// </summary>
public static class LocalApi
{
    private static string TokenFile => Path.Combine(AgentConfig.Folder, "ui-token");

    /// <summary>
    /// A fresh secret each time the agent takes the port, so one seen by another program that sat on the port while the
    /// agent was stopped is of no use afterwards. The window reads the file again for every request.
    /// </summary>
    private static string NewToken()
    {
        Directory.CreateDirectory(AgentConfig.Folder);
        string t = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
        File.Delete(TokenFile);
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite; // never readable by others
        using var writer = new StreamWriter(TokenFile, options);
        writer.Write(t);
        return t;
    }

    public sealed record ProbeRequest(string Server);
    public sealed record PairUiRequest(string Server, string Code, string DeviceName, string Fingerprint);
    public sealed record SettingsRequest(string DeviceName, string ScheduleUnit, int ScheduleEvery, int SpeedLimitKBps, string? AfterBackup,
        bool? SkipPowerIfSignedIn, bool? WatchChanges, bool? AllowPcRequests, bool? AllowPcJobs = null);
    public sealed record ImportRequest(string File);
    public sealed record RestoreBrowseRequest(string Resource, string? Folder);
    public sealed record OpenFolderRequest(string Path);
    public sealed record AutostartRequest(string Mode, bool? ShowStartTip);
    public sealed record UninstallRequest(string Settings, bool AllAccounts);
    public sealed record PauseRequest(bool Paused);
    public sealed record NotificationsRequest(string Notify, int KeepLogsDays, bool ShowStartTip);

    public static async Task<WebApplication> StartAsync(int port, CancellationToken stopping)
    {
        string token = "";   // made once this program owns the port
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(k => k.ListenLocalhost(port));
        var app = builder.Build();

        app.Use(async (ctx, next) =>
        {
            string host = ctx.Request.Host.Host;
            if (host is not ("127.0.0.1" or "localhost" or "[::1]" or "::1")) { ctx.Response.StatusCode = 403; return; }
            string given = ctx.Request.Headers["X-SS-Token"].ToString();
            if (token.Length == 0 || !CryptographicOperations.FixedTimeEquals(System.Text.Encoding.UTF8.GetBytes(given), System.Text.Encoding.UTF8.GetBytes(token)))
            {
                ctx.Response.StatusCode = 403;
                return;
            }
            ctx.Response.Headers["Cache-Control"] = "no-store";
            try { await next(ctx); }
            catch (Exception ex) when (ex is ServerException or IOException or UnauthorizedAccessException or InvalidOperationException)
            {
                ctx.Response.StatusCode = 400;
                await ctx.Response.WriteAsJsonAsync(new ErrorBody(ex.Message));
            }
        });

        MapConnection(app);
        MapJobs(app);
        MapSettings(app);
        MapRuns(app, stopping);
        MapSavedJobs(app);
        MapRestore(app, stopping);

        await app.StartAsync(stopping);
        token = NewToken();
        return app;
    }

    private static void MapConnection(WebApplication app)
    {
        app.MapGet("/api/state", () =>
        {
            var c = AgentConfig.Load();
            return Results.Json(new
            {
                paired = c.IsPaired, c.Server, c.ServerName, fingerprint = c.Fingerprint.Length > 0 ? Api.ShortFingerprint(c.Fingerprint) : "",
                c.DeviceName, c.Resources, scheduleUnit = Schedule.Of(c).Unit, scheduleEvery = Schedule.Of(c).Every, c.SpeedLimitKBps,
                nextRun = Schedule.Soonest(c) is { } next ? next <= DateTime.UtcNow ? "now" : next.ToLocalTime().ToString("G") : "",
                lastRun = c.LastRunUtc?.ToLocalTime().ToString("g"), c.LastResult,
                running = BackupRunner.IsRunning, progress = BackupRunner.Progress,
                suggestions = ResourceDiscovery.Suggest(), log = AgentLog.Tail(40), platform = BackupRunner.Platform, version = BackupRunner.Version,
                autostart = Autostart.Current(), allUsersStart = Autostart.SupportsAllUsers, c.ShowStartTip, installDir = AgentMaintenance.InstallDir,
                c.AfterBackup, c.SkipPowerIfSignedIn, powerPending = PowerControl.Pending,
                c.WatchChanges, c.AllowPcRequests, c.AllowPcJobs, c.AutomationPaused, signOutJobs = Daemon.SignOutCount(c), changed = ChangeWatcher.Changed, restoreStatus = RestoreEngine.Status,
                documents = RestoreEngine.DocumentsFolder,
                c.Notify, c.KeepLogsDays, lastNotice = RunMonitor.LastNotice,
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
    }

    private static void MapJobs(WebApplication app)
    {
        app.MapPost("/api/resources", (List<ResourceConfig> resources) =>
        {
            CheckJobs(resources);
            SaveJobs(resources);
            return Results.Json(new { ok = true });
        });

        app.MapPost("/api/targets/space", async (TargetSpaceRequest r) => Results.Json(await TargetSpaceAsync(r)));

        app.MapPost("/api/targets/restore", async (TargetRestoreRequest r) =>
        {
            var (restored, skipped, to) = await ExtraTargets.RestoreAsync(r.SetFile, r.To, r.Overwrite, CancellationToken.None);
            AgentLog.Write($"Restored {restored} file(s) from a target to {to}" + (skipped > 0 ? $", {skipped} already there were kept" : ""));
            return Results.Json(new { restored, skipped, to });
        });
    }

    /// <summary>Tidies the jobs the window sends, and refuses ones that can't be kept.</summary>
    private static void CheckJobs(List<ResourceConfig> resources)
    {
        foreach (var r in resources)
        {
            r.Name = r.Name.Trim();
            r.Path = r.Path.Trim();
            if (!JobsBackup.ValidName(r.Name))
                throw new InvalidOperationException($"'{r.Name}' can't be used as a name");
            if (!Path.IsPathFullyQualified(r.Path)) throw new InvalidOperationException($"'{r.Path}' needs to be a full path");
            if (r.ScheduleUnit.Length > 0 && !Schedule.Units.Contains(r.ScheduleUnit)) throw new InvalidOperationException($"'{r.ScheduleUnit}' is not a schedule");
            r.ScheduleEvery = r.ScheduleUnit.Length > 0 ? Schedule.Clamp(r.ScheduleUnit, r.ScheduleEvery) : 0;
            if (r.SpeedLimitKBps is < 0) r.SpeedLimitKBps = 0;
            r.Auto = JobAuto.Clean(r.Auto);
            if (r.AfterBackup is not ("" or PowerControl.None or PowerControl.Shutdown or PowerControl.Restart)) r.AfterBackup = "";
            r.ExtraTargets = r.ExtraTargets.Select(t => t.Trim()).Where(t => t.Length > 0).ToList();
            if (r.ExtraTargets.Count == 0) continue;
            if (r.Type.Length > 0) throw new InvalidOperationException("Extra targets are for backup jobs made on this computer.");
            if (ExtraTargets.Check(r.Path, r.ExtraTargets) is { } problem) throw new InvalidOperationException(problem);
        }
        if (resources.GroupBy(r => r.Name, StringComparer.OrdinalIgnoreCase).Any(g => g.Count() > 1))
            throw new InvalidOperationException("each item needs its own name");
    }

    private static void SaveJobs(List<ResourceConfig> resources)
    {
        AgentConfig.Update(c =>
        {
            // A job from the PC that is deleted here stays deleted.
            foreach (var gone in c.Resources.Where(o => o.PcJobId.Length > 0 && resources.All(n => n.PcJobId != o.PcJobId)))
                if (!c.DeclinedPcJobs.Contains(gone.PcJobId)) c.DeclinedPcJobs.Add(gone.PcJobId);
            // The window doesn't hold when each job last ran: keep what is recorded here.
            foreach (var r in resources) r.LastSuccessUtc = c.Resources.FirstOrDefault(o => o.Name == r.Name)?.LastSuccessUtc;
            c.Resources = resources;
        });
    }

    /// <summary>What each target of a job would need, and whether it has the room.</summary>
    private static async Task<SpaceAnswer> TargetSpaceAsync(TargetSpaceRequest r)
    {
        var cfg = AgentConfig.Load();
        var res = new ResourceConfig { Name = r.Name, Path = r.Path, Exclude = r.Exclude };
        double limit = StorageLimit.Percent(r.MaxFillPercent);
        var (files, _) = await Task.Run(() => BackupRunner.Scan(res));
        long all = files.Sum(f => f.Size);
        PcSpace? pc = null;
        try
        {
            if (cfg.IsPaired) { using var client = ServerClient.ForConfig(cfg); pc = await client.PcSpaceAsync(r.Name, CancellationToken.None); }
        }
        catch (Exception ex) when (ex is ServerException or OperationCanceledException) { /* the PC is away: unknown */ }
        var targets = new List<(string, long, long?, long?, string, double)>
        {
            ($"{(cfg.ServerName.Length > 0 ? cfg.ServerName : "The PC")} (target 1)", all, pc?.Free, pc?.Total, "", StorageLimit.Percent(pc?.Limit ?? 0)),
        };
        foreach (var (t, i) in r.ExtraTargets.Select((t, i) => (t, i)))
        {
            var (free, total, drive) = ExtraTargets.FreeAt(t);
            targets.Add(($"Target {i + 2} ({t})", ExtraTargets.Needed(t, files), free, total, drive, limit));
        }
        return ExtraTargets.Space(targets);
    }

    private static void MapSettings(WebApplication app)
    {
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
    }

    private static void MapRuns(WebApplication app, CancellationToken stopping)
    {
        app.MapPost("/api/backup", (string? job) =>
        {
            if (BackupRunner.IsRunning) throw new InvalidOperationException("a backup is already running");
            _ = Task.Run(async () =>
            {
                try { await PowerControl.AfterBackupAsync(await BackupRunner.RunAsync(AgentConfig.Load(), string.IsNullOrEmpty(job) ? null : job, stopping)); } catch { /* logged */ }
            });
            return Results.Json(new { ok = true });
        });

        app.MapGet("/api/run", (string? run, long? since) => Results.Json(RunMonitor.View(run ?? "", since ?? 0)));
        app.MapPost("/api/pause", (PauseRequest r) => { RunMonitor.Paused = r.Paused; return Results.Json(new { ok = true }); });
        app.MapPost("/api/stop", (string? job) =>
        {
            if (string.IsNullOrEmpty(job)) RunMonitor.Stop(); else RunMonitor.StopJob(job);
            return Results.Json(new { ok = true });
        });
        app.MapPost("/api/automation", (PauseRequest r) =>
        {
            AgentConfig.Update(c => c.AutomationPaused = r.Paused);
            AgentLog.Write(r.Paused ? "All automatic jobs paused." : "Automatic jobs resumed.");
            return Results.Json(new { ok = true });
        });
        app.MapPost("/api/signout", async () =>
        {
            try { await Daemon.RunSignOutAsync(stopping); }
            catch (OperationCanceledException) { AgentLog.Write("The backup before signing out was not finished."); }
            return Results.Json(new { ok = true });
        });
        app.MapGet("/api/notices", (long? after) => Results.Json(RunMonitor.Notices(after ?? 0)));
        app.MapPost("/api/notifications", (NotificationsRequest r) =>
        {
            AgentConfig.Update(c =>
            {
                if (r.Notify is "all" or "problems" or "never") c.Notify = r.Notify;
                c.KeepLogsDays = Math.Clamp(r.KeepLogsDays, 1, 3650);
                c.ShowStartTip = r.ShowStartTip;
            });
            return Results.Json(new { ok = true });
        });

        app.MapPost("/api/cancel-power", () => Results.Json(new { cancelled = PowerControl.Cancel() }));
    }

    private static void MapSavedJobs(WebApplication app)
    {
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
    }

    private static void MapRestore(WebApplication app, CancellationToken stopping)
    {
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

internal sealed record TargetSpaceRequest(string Name, string Path, List<string> Exclude, List<string> ExtraTargets, double MaxFillPercent = 0);
internal sealed record TargetRestoreRequest(string SetFile, string To, bool Overwrite);
