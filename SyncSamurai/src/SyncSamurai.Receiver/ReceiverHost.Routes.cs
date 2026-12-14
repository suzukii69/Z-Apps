using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using SyncSamurai.Core;
using SyncSamurai.Protocol;

namespace SyncSamurai.Receiver;

/// <summary>What a paired device can ask of the receiver: pairing, the jobs made on the PC, backups and restores.</summary>
public sealed partial class ReceiverHost
{
    // ---------- endpoints ----------

    private void Map(WebApplication app)
    {
        app.Use(async (ctx, next) =>
        {
            try { await next(ctx); }
            catch (ReceiverException ex) { await Fail(ctx, ex.Status, ex.Message); }
            catch (Microsoft.AspNetCore.Http.BadHttpRequestException ex) { await Fail(ctx, 400, ex.Message); }
            catch (OperationCanceledException) when (ctx.RequestAborted.IsCancellationRequested) { }
            catch (Exception ex)
            {
                _log($"Receiver error on {ctx.Request.Path}: {ex.Message}");
                await Fail(ctx, 500, "the PC couldn't store that: " + ex.Message);
            }
        });

        MapJobRoutes(app);
        MapBackupRoutes(app);
        MapRestoreRoutes(app);

        app.MapGet("/api/info", () =>
        {
            var cfg = ReceiverConfig.Load(_paths);
            return Results.Json(new ServerInfo("SyncSamurai", Api.ProtocolVersion, cfg.ServerName, _fingerprint, cfg.PairingOpen), Api.Json);
        });

        // (Delegate): a plain method group or one-line lambda would drop the answer.
        app.MapPost("/api/pair", (Delegate)PairAsync);

        app.MapPost("/api/v1/hello", async (HttpContext ctx) =>
        {
            var d = Auth(ctx);
            var req = await Read<HelloRequest>(ctx);
            ReceiverConfig.Update(_paths, c =>
            {
                if (c.Devices.FirstOrDefault(x => x.Id == d.Id) is not { } dev) return;
                dev.LastSeenUtc = DateTime.UtcNow;
                dev.AgentVersion = req.AgentVersion;
                dev.Resources = req.Resources.Take(100).ToList();
            });
            return Results.Json(new { ok = true });
        });

        app.MapPost("/api/v1/checkin", async (HttpContext ctx) =>
        {
            var d = Auth(ctx);
            var req = await Read<CheckInRequest>(ctx);
            DeviceMonitor.Record(_paths, d.Id, req);
            // An updated agent is known at once, not only after its next backup: what it can be asked to do depends on it.
            if (req.AgentVersion is { Length: > 0 and <= 40 } version && version != d.AgentVersion)
                ReceiverConfig.Update(_paths, cfg =>
                {
                    if (cfg.Devices.FirstOrDefault(x => x.Id == d.Id) is { } dev) dev.AgentVersion = version;
                });
            var taken = (req.Applied ?? new()).ToHashSet(StringComparer.Ordinal);
            if (d.Changes.Any(c => taken.Contains(c.Id)) || d.Commands.Any(c => taken.Contains(c.Id)))
                ReceiverConfig.Update(_paths, cfg =>
                {
                    if (cfg.Devices.FirstOrDefault(x => x.Id == d.Id) is not { } dev) return;
                    dev.Changes.RemoveAll(c => taken.Contains(c.Id));
                    dev.Commands.RemoveAll(c => taken.Contains(c.Id));
                });
            return Results.Json(new CheckInResponse(req.AllowRequests && DeviceMonitor.TakeRequest(_paths, d.Id),
                req.AllowPcJobs ? d.Jobs.Select(j => j.ForDevice()).ToList() : null,
                req.AllowPcJobs ? d.Changes.Where(c => !taken.Contains(c.Id)).ToList() : null,
                req.AllowRequests ? DeviceMonitor.Commands(d, DateTime.UtcNow).Where(c => !taken.Contains(c.Id)).ToList() : null), Api.Json);
        });
    }

    private void MapJobRoutes(WebApplication app)
    {
        // Jobs set up in the app: the device names one of ITS jobs and may only reach that job's folder.
        app.MapGet("/api/v1/job/{job}/files", (HttpContext ctx, string job) =>
        {
            var d = Auth(ctx);
            var (folder, j) = JobFor(d, job);
            if (!folder.Exists) throw new ReceiverException(404, "the job's folder on the PC is missing");
            UseJobFolder(ctx, d, j);
            return Results.Json(folder.List(), Api.Json);
        });

        app.MapGet("/api/v1/job/{job}/file", (HttpContext ctx, string job, string path) =>
        {
            var d = Auth(ctx);
            var (folder, j) = JobFor(d, job);
            UseJobFolder(ctx, d, j);
            string full = folder.Resolve(path);
            if (!File.Exists(full)) throw new ReceiverException(404, "that file is no longer on the PC");
            return Results.File(full, "application/octet-stream");
        });

        app.MapPut("/api/v1/job/{job}/file", async (HttpContext ctx, string job, string path, long offset, long size, long mtime, string sha256) =>
        {
            var d = Auth(ctx);
            var (folder, j) = JobFor(d, job);
            if (j.Type != PcJob.TwoWay) throw new ReceiverException(403, "this job only copies from the PC");
            if (mtime is < 0 or > 253_000_000_000_000) throw new ReceiverException(400, "bad time");
            UseJobFolder(ctx, d, j);
            return Results.Json(await folder.ReceiveAsync(path, offset, size, mtime, sha256, ctx.Request.Body, ctx.RequestAborted,
                ReceiverConfig.Load(_paths).MaxFillPercent), Api.Json);
        });

        app.MapDelete("/api/v1/job/{job}/file", (HttpContext ctx, string job, string path) =>
        {
            var d = Auth(ctx);
            var (folder, j) = JobFor(d, job);
            if (j.Type != PcJob.TwoWay) throw new ReceiverException(403, "this job only copies from the PC");
            UseJobFolder(ctx, d, j);
            folder.Remove(path);
            return Results.Json(new { ok = true });
        });

        app.MapPost("/api/v1/job/{job}/done", async (HttpContext ctx, string job) =>
        {
            var d = Auth(ctx);
            var (_, j) = JobFor(d, job);
            var req = await Read<JobDone>(ctx);
            _leases.Finish(d.Id, j.PcPath);
            string summary = (req.Summary ?? "")[..Math.Min((req.Summary ?? "").Length, 500)];
            ReceiverConfig.Update(_paths, c =>
            {
                if (c.Devices.FirstOrDefault(x => x.Id == d.Id) is not { } dev) return;
                dev.LastSeenUtc = dev.LastBackupUtc = DateTime.UtcNow;
                dev.LastResult = summary;
                dev.Finished(j.Name);
            });
            _log($"[{d.Name}] job finished: {summary}");
            if (req.Problem) BackupFinished?.Invoke(d.Name, summary, true);
            return Results.Json(new { ok = true });
        });
    }

    private void MapBackupRoutes(WebApplication app)
    {
        app.MapPost("/api/v1/progress", async (HttpContext ctx) =>
        {
            var d = Auth(ctx);
            DeviceMonitor.RecordProgress(_paths, d.Id, await Read<BackupProgress>(ctx));
            // A Stop can't wait for the next check-in: it rides back on the report.
            var stops = DeviceMonitor.Commands(d, DateTime.UtcNow).Where(c => c.Action == DeviceCommand.Stop).ToList();
            return Results.Json(new ProgressAnswer(true, stops.Count > 0 ? stops : null), Api.Json);
        });

        app.MapPost("/api/v1/manifest", async (HttpContext ctx) =>
        {
            var d = Auth(ctx);
            // A whole phone or home folder can list hundreds of thousands of files.
            if (ctx.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } limit)
                limit.MaxRequestBodySize = 512L * 1024 * 1024;
            var req = await Read<ManifestRequest>(ctx);
            string resource = CheckResource(req.Resource);
            UseBackupFolder(ctx, d, resource);
            var store = StoreFor(d);
            var needed = store.Needed(resource, req.Files);
            string sid = Guid.NewGuid().ToString("N");
            _sessions[sid] = new Session(d.Id, resource, req.Files.Select(f => f.Path).ToHashSet(StringComparer.Ordinal), req.Complete, DateTime.UtcNow);
            return Results.Json(new ManifestResponse(sid, needed), Api.Json);
        });

        app.MapPost("/api/v1/upload", async (HttpContext ctx) =>
        {
            var d = Auth(ctx);
            var req = await Read<UploadStart>(ctx);
            UseBackupFolder(ctx, d, CheckResource(req.Resource));
            var state = StoreFor(d).StartUpload(req, ReceiverConfig.Load(_paths).MaxFillPercent);
            if (state.Done) { if (_sessions.TryGetValue(req.SessionId, out var s0)) Interlocked.Increment(ref s0.Stored); }
            else _uploadSession[state.UploadId] = req.SessionId;
            return Results.Json(state, Api.Json);
        });

        app.MapPut("/api/v1/upload/{id}", async (HttpContext ctx, string id, long offset) =>
        {
            var d = Auth(ctx);
            if (_uploadSession.TryGetValue(id, out var session) && _sessions.TryGetValue(session, out var running) && running.DeviceId == d.Id)
                UseBackupFolder(ctx, d, running.Resource);
            var state = await StoreFor(d).AppendAsync(id, offset, ctx.Request.Body, ctx.RequestAborted);
            if (state.Done && _uploadSession.TryRemove(id, out var sid) && _sessions.TryGetValue(sid, out var s))
                Interlocked.Increment(ref s.Stored);
            return Results.Json(state, Api.Json);
        });

        app.MapPost("/api/v1/finish", (Delegate)FinishBackupAsync);

        app.MapGet("/api/v1/space", (HttpContext ctx, string resource) =>
        {
            var d = Auth(ctx);
            string? there = BackupFolder(d, CheckResource(resource));
            while (there is not null && !Directory.Exists(there)) there = Path.GetDirectoryName(there);
            var volume = there is null ? null : Core.Execution.FreeSpace.Volume(there);
            return Results.Json(new PcSpace(volume?.Free, volume?.Total, ReceiverConfig.Load(_paths).MaxFillPercent), Api.Json);
        });

        // A multi-target backup's note: where the files came from and every target. It is not one of the backed-up files.
        app.MapPost("/api/v1/backup-set", async (HttpContext ctx, string resource) =>
        {
            var d = Auth(ctx);
            var set = await Read<BackupSet>(ctx);
            string name = BackupSet.FileNameOf(new string(set.JobId.Where(char.IsAsciiLetterOrDigit).ToArray()));
            UseBackupFolder(ctx, d, CheckResource(resource));
            string folder = BackupFolder(d, resource);
            Directory.CreateDirectory(folder);
            var here = new BackupSetFolder(folder, BackupSet.Describe(folder).VolumeLabel);
            await File.WriteAllTextAsync(Path.Combine(folder, name), (set with { Targets = set.Targets.Prepend(here).ToList(), ThisTarget = 1 }).ToJson());
            return Results.Json(new { ok = true }, Api.Json);
        });
    }

    private void MapRestoreRoutes(WebApplication app)
    {
        app.MapGet("/api/v1/resources", (HttpContext ctx) => Results.Json(StoreFor(Auth(ctx)).Resources(), Api.Json));

        app.MapGet("/api/v1/files", (HttpContext ctx, string resource) =>
            Results.Json(StoreFor(Auth(ctx)).Index(CheckResource(resource)), Api.Json));

        app.MapGet("/api/v1/file", (HttpContext ctx, string resource, string path) =>
        {
            var d = Auth(ctx);
            UseBackupFolder(ctx, d, CheckResource(resource));
            var found = StoreFor(d).Find(resource, path) ?? throw new ReceiverException(404, "not in the backup");
            return Results.File(found.FullPath, "application/octet-stream", enableRangeProcessing: true,
                lastModified: new DateTimeOffset(Api.FromUnixMs(found.Info.MtimeUnixMs)));
        });
    }

    private async Task<IResult> PairAsync(HttpContext ctx)
    {
        var req = await Read<PairRequest>(ctx);
        string ip = ctx.Connection.RemoteIpAddress?.ToString() ?? "?";
        if (_pairFailures.TryGetValue(ip, out var f) && f.Count >= 10 && DateTime.UtcNow - f.Since < TimeSpan.FromMinutes(15))
            throw new ReceiverException(429, "too many wrong codes; try again later");

        DeviceRecord? device = null;
        string token = Base64Url(RandomNumberGenerator.GetBytes(32));
        string? error = null;
        ReceiverConfig.Update(_paths, cfg =>
        {
            if (cfg.Pairing is not { } p || p.ExpiresUtc < DateTime.UtcNow) { error = "pairing isn't open on the PC (start it in Device backups)"; return; }
            if (!ReceiverConfig.SameHash(p.CodeHash, ReceiverConfig.Hash(req.Code.Trim())))
            {
                if (++p.FailedAttempts >= 5) cfg.Pairing = null;
                error = "wrong code";
                return;
            }
            string name = string.IsNullOrWhiteSpace(req.DeviceName) ? "Device" : req.DeviceName.Trim()[..Math.Min(60, req.DeviceName.Trim().Length)];
            device = new DeviceRecord
            {
                Name = name, Platform = req.Platform, AgentVersion = req.AgentVersion,
                TokenHash = ReceiverConfig.Hash(token), Folder = cfg.NewDeviceFolder(name, req.Platform ?? ""), PairedUtc = DateTime.UtcNow,
            };
            cfg.Devices.Add(device);
            cfg.Pairing = null; // one code, one device
        });
        if (error is not null)
        {
            _pairFailures.AddOrUpdate(ip, (1, DateTime.UtcNow), (_, old) => (old.Count + 1, old.Since));
            throw new ReceiverException(403, error);
        }
        _log($"Paired a new device: {device!.Name} ({device.Platform})");
        return Results.Json(new PairResponse(device.Id, token, ReceiverConfig.Load(_paths).ServerName), Api.Json);
    }

    private async Task<IResult> FinishBackupAsync(HttpContext ctx)
    {
        var d = Auth(ctx);
        var req = await Read<FinishRequest>(ctx);
        if (!_sessions.TryRemove(req.SessionId, out var s) || s.DeviceId != d.Id) throw new ReceiverException(404, "unknown session");
        UseBackupFolder(ctx, d, s.Resource);
        _leases.Finish(d.Id, BackupFolder(d, s.Resource));
        int recycled = 0;
        string? warning = null;
        if (req.MirrorDeletes && s.Complete && req.Errors == 0) (recycled, warning) = StoreFor(d).MirrorDeletes(s.Resource, s.Present);
        bool problem = req.Errors > 0 || warning is not null;
        string summary = $"{s.Resource}: {s.Present.Count} file(s) checked" +
                         (recycled > 0 ? $", {recycled} removed (kept in Recycle)" : "") +
                         (req.Errors > 0 ? $", {req.Errors} could not be read on the device" : "") +
                         (warning is not null ? ". " + warning : "") + (req.Note is { Length: > 0 } n ? $" ({n})" : "");
        ReceiverConfig.Update(_paths, c =>
        {
            if (c.Devices.FirstOrDefault(x => x.Id == d.Id) is not { } dev) return;
            dev.LastSeenUtc = DateTime.UtcNow;
            dev.LastBackupUtc = DateTime.UtcNow;
            dev.LastResult = summary;
            dev.Finished(s.Resource);
        });
        _log($"[{d.Name}] backup finished: {summary}");
        if (s.Stored > 0 || recycled > 0 || problem) BackupFinished?.Invoke(d.Name, summary, problem); // nothing new: no notice
        return Results.Json(new FinishResponse(s.Stored, recycled, warning), Api.Json);
    }
}
