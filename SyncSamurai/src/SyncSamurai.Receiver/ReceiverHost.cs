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
public sealed partial class ReceiverHost : IAsyncDisposable
{
    private readonly AppPaths _paths;
    private readonly Action<string> _log;
    private WebApplication? _app;
    private readonly ConcurrentDictionary<string, DeviceStore> _stores = new();
    private readonly ConcurrentDictionary<string, Session> _sessions = new();
    private readonly ConcurrentDictionary<string, string> _uploadSession = new();
    private readonly FolderLeases _leases;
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
        _leases = new FolderLeases(paths);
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
            _leases.Expire(DateTime.MaxValue); // nothing is being served any more
            _log("Backup receiver stopped.");
        }
    }

    public async ValueTask DisposeAsync() => await StopAsync();

    // While a request runs, the folder it touches is closed to the jobs on this PC (and to other devices).
    private void UseJobFolder(HttpContext ctx, DeviceRecord d, PcJobRecord job) =>
        EndWithRequest(ctx, _leases.Use(d.Id, $"{d.Name}: {job.Name}", job.PcPath));

    private void UseBackupFolder(HttpContext ctx, DeviceRecord d, string resource) =>
        EndWithRequest(ctx, _leases.Use(d.Id, $"{d.Name}: backup of {resource}", BackupFolder(d, resource)));

    private string BackupFolder(DeviceRecord d, string resource) =>
        Path.Combine(ReceiverConfig.Load(_paths).BackupRoot, d.Folder, PathMapper.SafeSegment(resource));

    private static void EndWithRequest(HttpContext ctx, IDisposable use) =>
        ctx.Response.OnCompleted(() => { use.Dispose(); return Task.CompletedTask; });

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
        // Uploads that were cut off and never finished: forget them with their session, or they pile up in the service.
        foreach (var (upload, session) in _uploadSession)
            if (!_sessions.ContainsKey(session)) _uploadSession.TryRemove(upload, out _);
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
