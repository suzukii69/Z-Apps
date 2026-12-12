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

/// <summary>
/// The backup receiver: an HTTPS endpoint that paired devices upload their backups to.
/// Hosted by the desktop app, the background service or "ssync serve" (whichever runs; see <see cref="ReceiverLock"/>).
/// </summary>
public sealed class ReceiverHost : IAsyncDisposable
{
    private readonly AppPaths _paths;
    private readonly Action<string> _log;
    private WebApplication? _app;
    private readonly ConcurrentDictionary<string, DeviceStore> _stores = new();
    private readonly ConcurrentDictionary<string, Session> _sessions = new();
    private readonly ConcurrentDictionary<string, string> _uploadSession = new();
    private readonly ConcurrentDictionary<string, (int Count, DateTime Since)> _pairFailures = new();
    private string _fingerprint = "";
    private Timer? _cleanup;
    private DiscoveryResponder? _discovery;

    private sealed record Session(string DeviceId, string Resource, HashSet<string> Present, bool Complete, DateTime StartedUtc)
    {
        public int Stored;
    }

    public ReceiverHost(AppPaths paths, Action<string> log)
    {
        _paths = paths;
        _log = log;
    }

    public string Fingerprint => _fingerprint;
    public int Port { get; private set; }
    public bool IsRunning => _app is not null;

    /// <summary>Raised after a device finishes a backup (device name, summary, problem?).</summary>
    public event Action<string, string, bool>? BackupFinished;

    public async Task StartAsync(int? portOverride = null)
    {
        var cfg = ReceiverConfig.Load(_paths);
        Port = portOverride ?? cfg.Port;
        var cert = ReceiverCertificate.LoadOrCreate(_paths);
        _fingerprint = Api.Fingerprint(cert.RawData);
        Directory.CreateDirectory(cfg.BackupRoot);

        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(k =>
        {
            k.Limits.MaxRequestBodySize = Api.ChunkBytes * 2L;
            k.Limits.MinRequestBodyDataRate = new MinDataRate(100, TimeSpan.FromSeconds(30));
            // SYNCSAMURAI_RECEIVER_LOOPBACK=1 (automated tests): this PC only, so no firewall prompt appears.
            if (Environment.GetEnvironmentVariable("SYNCSAMURAI_RECEIVER_LOOPBACK") == "1") k.ListenLocalhost(Port, o => o.UseHttps(cert));
            else k.ListenAnyIP(Port, o => o.UseHttps(cert));
        });
        builder.Services.ConfigureHttpJsonOptions(o =>
        {
            o.SerializerOptions.PropertyNamingPolicy = Api.Json.PropertyNamingPolicy;
            o.SerializerOptions.DefaultIgnoreCondition = Api.Json.DefaultIgnoreCondition;
        });
        var app = builder.Build();
        Map(app);
        await app.StartAsync();
        _app = app;
        _cleanup = new Timer(_ => Cleanup(), null, TimeSpan.FromMinutes(5), TimeSpan.FromHours(6));
        try
        {
            _discovery = new DiscoveryResponder(Port, cfg.ServerName, _fingerprint,
                loopbackOnly: Environment.GetEnvironmentVariable("SYNCSAMURAI_RECEIVER_LOOPBACK") == "1");
        }
        catch (System.Net.Sockets.SocketException ex)
        {
            _log($"Phones won't find this PC by themselves (type the address instead): {ex.Message}");
        }
        _log($"Backup receiver listening on port {Port} (certificate {Api.ShortFingerprint(_fingerprint)}…), saving to {cfg.BackupRoot}");
    }

    public async Task StopAsync()
    {
        _cleanup?.Dispose();
        _discovery?.Dispose();
        _discovery = null;
        if (_app is { } a)
        {
            _app = null;
            using (var stopIn = new CancellationTokenSource(TimeSpan.FromSeconds(5))) await a.StopAsync(stopIn.Token);
            await a.DisposeAsync();
            _log("Backup receiver stopped.");
        }
    }

    public async ValueTask DisposeAsync() => await StopAsync();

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

        app.MapGet("/api/info", () =>
        {
            var cfg = ReceiverConfig.Load(_paths);
            return Results.Json(new ServerInfo("SyncSamurai", Api.ProtocolVersion, cfg.ServerName, _fingerprint, cfg.PairingOpen), Api.Json);
        });

        app.MapPost("/api/pair", async (HttpContext ctx) =>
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
        });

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
            return Results.Json(new CheckInResponse(req.AllowRequests && DeviceMonitor.TakeRequest(_paths, d.Id),
                req.AllowPcJobs ? d.Jobs.Select(j => j.ForDevice()).ToList() : null), Api.Json);
        });

        // Jobs set up in the app: the device names one of ITS jobs and may only reach that job's folder.
        app.MapGet("/api/v1/job/{job}/files", (HttpContext ctx, string job) =>
        {
            var (folder, _) = JobFor(Auth(ctx), job);
            if (!folder.Exists) throw new ReceiverException(404, "the job's folder on the PC is missing");
            return Results.Json(folder.List(), Api.Json);
        });

        app.MapGet("/api/v1/job/{job}/file", (HttpContext ctx, string job, string path) =>
        {
            var (folder, _) = JobFor(Auth(ctx), job);
            string full = folder.Resolve(path);
            if (!File.Exists(full)) throw new ReceiverException(404, "that file is no longer on the PC");
            return Results.File(full, "application/octet-stream");
        });

        app.MapPut("/api/v1/job/{job}/file", async (HttpContext ctx, string job, string path, long offset, long size, long mtime, string sha256) =>
        {
            var (folder, j) = JobFor(Auth(ctx), job);
            if (j.Type != PcJob.TwoWay) throw new ReceiverException(403, "this job only copies from the PC");
            if (mtime is < 0 or > 253_000_000_000_000) throw new ReceiverException(400, "bad time");
            return Results.Json(await folder.ReceiveAsync(path, offset, size, mtime, sha256, ctx.Request.Body, ctx.RequestAborted), Api.Json);
        });

        app.MapDelete("/api/v1/job/{job}/file", (HttpContext ctx, string job, string path) =>
        {
            var (folder, j) = JobFor(Auth(ctx), job);
            if (j.Type != PcJob.TwoWay) throw new ReceiverException(403, "this job only copies from the PC");
            folder.Remove(path);
            return Results.Json(new { ok = true });
        });

        app.MapPost("/api/v1/job/{job}/done", async (HttpContext ctx, string job) =>
        {
            var d = Auth(ctx);
            var (_, j) = JobFor(d, job);
            var req = await Read<JobDone>(ctx);
            string summary = (req.Summary ?? "")[..Math.Min((req.Summary ?? "").Length, 500)];
            ReceiverConfig.Update(_paths, c =>
            {
                if (c.Devices.FirstOrDefault(x => x.Id == d.Id) is not { } dev) return;
                dev.LastSeenUtc = dev.LastBackupUtc = DateTime.UtcNow;
                dev.LastResult = summary;
            });
            _log($"[{d.Name}] job finished: {summary}");
            if (req.Problem) BackupFinished?.Invoke(d.Name, summary, true);
            return Results.Json(new { ok = true });
        });

        app.MapPost("/api/v1/progress", async (HttpContext ctx) =>
        {
            var d = Auth(ctx);
            DeviceMonitor.RecordProgress(_paths, d.Id, await Read<BackupProgress>(ctx));
            return Results.Json(new { ok = true });
        });

        app.MapPost("/api/v1/manifest", async (HttpContext ctx) =>
        {
            var d = Auth(ctx);
            // A whole phone or home folder can list hundreds of thousands of files.
            if (ctx.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } limit)
                limit.MaxRequestBodySize = 512L * 1024 * 1024;
            var req = await Read<ManifestRequest>(ctx);
            string resource = CheckResource(req.Resource);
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
            CheckResource(req.Resource);
            var state = StoreFor(d).StartUpload(req);
            if (state.Done) { if (_sessions.TryGetValue(req.SessionId, out var s0)) Interlocked.Increment(ref s0.Stored); }
            else _uploadSession[state.UploadId] = req.SessionId;
            return Results.Json(state, Api.Json);
        });

        app.MapPut("/api/v1/upload/{id}", async (HttpContext ctx, string id, long offset) =>
        {
            var d = Auth(ctx);
            var state = await StoreFor(d).AppendAsync(id, offset, ctx.Request.Body, ctx.RequestAborted);
            if (state.Done && _uploadSession.TryRemove(id, out var sid) && _sessions.TryGetValue(sid, out var s))
                Interlocked.Increment(ref s.Stored);
            return Results.Json(state, Api.Json);
        });

        app.MapPost("/api/v1/finish", async (HttpContext ctx) =>
        {
            var d = Auth(ctx);
            var req = await Read<FinishRequest>(ctx);
            if (!_sessions.TryRemove(req.SessionId, out var s) || s.DeviceId != d.Id) throw new ReceiverException(404, "unknown session");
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
            });
            _log($"[{d.Name}] backup finished: {summary}");
            if (s.Stored > 0 || recycled > 0 || problem) BackupFinished?.Invoke(d.Name, summary, problem); // nothing new: no notice
            return Results.Json(new FinishResponse(s.Stored, recycled, warning), Api.Json);
        });

        app.MapGet("/api/v1/resources", (HttpContext ctx) => Results.Json(StoreFor(Auth(ctx)).Resources(), Api.Json));

        app.MapGet("/api/v1/files", (HttpContext ctx, string resource) =>
            Results.Json(StoreFor(Auth(ctx)).Index(CheckResource(resource)), Api.Json));

        app.MapGet("/api/v1/file", (HttpContext ctx, string resource, string path) =>
        {
            var found = StoreFor(Auth(ctx)).Find(CheckResource(resource), path) ?? throw new ReceiverException(404, "not in the backup");
            return Results.File(found.FullPath, "application/octet-stream", enableRangeProcessing: true,
                lastModified: new DateTimeOffset(Api.FromUnixMs(found.Info.MtimeUnixMs)));
        });
    }

    private DeviceRecord Auth(HttpContext ctx)
    {
        string header = ctx.Request.Headers.Authorization.ToString();
        if (!header.StartsWith("Bearer ", StringComparison.Ordinal)) throw new ReceiverException(401, "not paired");
        var device = ReceiverConfig.Load(_paths).DeviceForToken(header[7..].Trim())
                     ?? throw new ReceiverException(401, "this device isn't paired with this PC any more; pair it again");
        return device;
    }

    private (JobFolder Folder, PcJobRecord Job) JobFor(DeviceRecord d, string id)
    {
        var job = d.Jobs.FirstOrDefault(j => j.Id == id && j.Type != PcJob.Backup) ?? throw new ReceiverException(404, "that job was removed on the PC");
        string recycle = Path.Combine(ReceiverConfig.Load(_paths).BackupRoot, d.Folder, "_ssync", "Recycle");
        return (new JobFolder(job.PcPath, recycle), job);
    }

    private DeviceStore StoreFor(DeviceRecord d) =>
        _stores.GetOrAdd(d.Id, _ => new DeviceStore(ReceiverConfig.Load(_paths).BackupRoot, d));

    private static string CheckResource(string resource)
    {
        if (string.IsNullOrWhiteSpace(resource) || resource.Length > 120 || resource.Contains('/') || resource.Contains('\\')
            || resource is "." or ".." or "_ssync")
            throw new ReceiverException(400, "bad resource name");
        return resource;
    }

    private static async Task<T> Read<T>(HttpContext ctx) =>
        await ctx.Request.ReadFromJsonAsync<T>(Api.Json, ctx.RequestAborted) ?? throw new ReceiverException(400, "empty request");

    private static Task Fail(HttpContext ctx, int status, string message)
    {
        if (ctx.Response.HasStarted) return Task.CompletedTask;
        ctx.Response.StatusCode = status;
        return ctx.Response.WriteAsJsonAsync(new ErrorBody(message), Api.Json);
    }

    private static string Base64Url(byte[] b) => Convert.ToBase64String(b).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private void Cleanup()
    {
        var cfg = ReceiverConfig.Load(_paths);
        foreach (var d in cfg.Devices)
            try { StoreFor(d).Cleanup(cfg.KeepDays); } catch (Exception ex) { _log($"Cleanup for {d.Name} failed: {ex.Message}"); }
        foreach (var (id, s) in _sessions)
            if (DateTime.UtcNow - s.StartedUtc > TimeSpan.FromDays(1)) _sessions.TryRemove(id, out _);
    }
}

/// <summary>
/// Makes sure only one process (app, service or "ssync serve") runs the receiver for a data folder.
/// </summary>
public sealed class ReceiverLock : IDisposable
{
    private readonly FileStream _fs;
    private ReceiverLock(FileStream fs) => _fs = fs;

    public static ReceiverLock? TryAcquire(AppPaths paths)
    {
        try
        {
            Directory.CreateDirectory(Path.Combine(paths.DataDir, "locks"));
            return new ReceiverLock(new FileStream(Path.Combine(paths.DataDir, "locks", "receiver.lock"), FileMode.OpenOrCreate,
                FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose));
        }
        catch (IOException) { return null; }
    }

    public void Dispose() => _fs.Dispose();
}
